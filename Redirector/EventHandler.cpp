#include "EventHandler.h"

#include "DNSHandler.h"
#include "IocpPool.h"
#include "IPEventHandler.h"
#include "TCPHandler.h"
#include "Utils.h"

#include <optional>

extern atomic<USHORT> tcpListen;

DWORD CurrentID = 0;

constexpr size_t MaxUdpContexts = 1024;
constexpr size_t MaxUdpPacketsPerEndpoint = 64;
constexpr size_t MaxUdpTotalPackets = 4096;
constexpr size_t MaxUdpTotalBytes = 16 * 1024 * 1024;
constexpr size_t MaxProcessCacheEntries = 256;

atomic_ullong UP = { 0 };
atomic_ullong DL = { 0 };

namespace
{
	struct PendingUdpPacket
	{
		SOCKADDR_IN6 target{};
		vector<char> payload;
		string matchedRule;
		string ruleSource;
	};

	struct UdpContext : enable_shared_from_this<UdpContext>
	{
		ENDPOINT_ID id = 0;
		DWORD pid = 0;
		atomic<uint16_t> localPort{ 0 };
		string processName;
		string processPath;
		string parentName;
		string matchedRule;
		string ruleSource;
		mutex lock;
		shared_ptr<SocksHelper::UDP> remote;
		vector<char> options;
		bool optionsCaptured = false;
		atomic<bool> closing{ false };
		bool scheduled = false;
		deque<PendingUdpPacket> queue;
		size_t queuedBytes = 0;
	};

	struct UdpEndpointMeta
	{
		DWORD pid = 0;
		atomic<uint16_t> localPort{ 0 };
		string processName;
		string processPath;
		string parentName;
		bool isHandledProcess = false;
		bool bypass = false;
		bool lookupPending = false;
		string matchedRule;
		string ruleSource;
		uint64_t generation = 0;
		chrono::steady_clock::time_point retryProcessLookup = (chrono::steady_clock::time_point::max)();
	};

	mutex udpContextLock;
	map<ENDPOINT_ID, shared_ptr<UdpContext>> udpContext;
	mutex g_udpMetaLock;
	unordered_map<ENDPOINT_ID, shared_ptr<UdpEndpointMeta>> g_udpMeta;

	mutex g_udpDispatchLock;
	condition_variable g_udpDispatchCv;
	deque<shared_ptr<UdpContext>> g_udpDispatchQueue;
	vector<thread> g_udpWorkers;
	atomic<bool> g_udpStopping{ true };
	size_t g_udpTotalPackets = 0;
	size_t g_udpTotalBytes = 0;
	vector<char> CopyUdpOptions(PNF_UDP_OPTIONS options)
	{
		if (options == nullptr)
			return {};
		const size_t optLen = options->optionsLength > 0 ? static_cast<size_t>(options->optionsLength) : 0;
		const size_t total = offsetof(NF_UDP_OPTIONS, options) + optLen;
		vector<char> out(total);
		memcpy(out.data(), options, total);
		return out;
	}

	void DropQueueLocked(UdpContext& ctx)
	{
		if (ctx.queue.empty())
			return;

		lock_guard<mutex> dl(g_udpDispatchLock);
		g_udpTotalPackets = g_udpTotalPackets >= ctx.queue.size() ? (g_udpTotalPackets - ctx.queue.size()) : 0;
		g_udpTotalBytes = g_udpTotalBytes >= ctx.queuedBytes ? (g_udpTotalBytes - ctx.queuedBytes) : 0;
		ctx.queue.clear();
		ctx.queuedBytes = 0;
	}

	IpFilterDecision EvaluateUdpIpFilter(const sockaddr* target)
	{
		shared_lock<shared_mutex> sl(ruleLock);
		return EvaluateIpFilter(target, bypassIpList, handleIpList);
	}

	void CloseUdpTarget(ENDPOINT_ID id, const sockaddr* target)
	{
		string ip;
		uint16_t port = 0;
		if (FormatNormalizedIpPort(target, ip, port))
			ConnectionTracker::CloseUdpFlow(id, ip, port, "UDP IP rule changed");
	}

	void ProcessUdpContext(const shared_ptr<UdpContext>& ctx)
	{
		for (;;)
		{
			if (g_udpStopping.load() || ctx->closing.load())
			{
				lock_guard<mutex> cl(ctx->lock);
				DropQueueLocked(*ctx);
				ctx->scheduled = false;
				return;
			}

			shared_ptr<SocksHelper::UDP> remote;
			vector<char> optionsSnapshot;
			bool needSetup = false;

			{
				lock_guard<mutex> cl(ctx->lock);
				if (ctx->closing.load() || g_udpStopping.load())
				{
					DropQueueLocked(*ctx);
					ctx->scheduled = false;
					return;
				}

				if (ctx->remote && ctx->remote->stopping.load())
				{
					if (!ctx->remote->CanRetry())
					{
						DropQueueLocked(*ctx);
						ctx->scheduled = false;
						return;
					}
					ctx->remote = make_shared<SocksHelper::UDP>();
				}

				if (!ctx->remote)
					ctx->remote = make_shared<SocksHelper::UDP>();

				remote = ctx->remote;
				if (!remote->ready.load())
				{
					needSetup = true;
					optionsSnapshot = ctx->options;
				}
			}

			if (needSetup)
			{
				if (!remote->Associate() || !remote->CreateUDP())
				{
					remote->Stop();
					{
						lock_guard<mutex> cl(ctx->lock);
						DropQueueLocked(*ctx);
						ctx->scheduled = false;
					}
					if (trackConnections.load())
					{
						ConnectionTracker::ConnectionEventInput ev{};
						ev.action = ConnectionTracker::EventAction::Error;
						ev.protocol = ConnectionTracker::Protocol::Udp;
						ev.pid = ctx->pid;
						ev.processName = ctx->processName;
						ev.processPath = ctx->processPath;
						ev.parentName = ctx->parentName;
						ev.matchedRule = ctx->matchedRule;
						ev.ruleSource = "UDP";
						ev.detail = "SOCKS5 UDP associate failed";
						ev.deduplicate = true;
						ConnectionTracker::RecordEvent(ev);
						ConnectionTracker::CloseUdpEndpoint(ctx->id, "UDP relay setup failed");
					}
					return;
				}

				weak_ptr<UdpContext> weakCtx = ctx;
				weak_ptr<SocksHelper::UDP> weakRemote = remote;
				const ENDPOINT_ID endpointId = ctx->id;
				auto onPacket = [weakCtx, weakRemote, endpointId, opts = std::move(optionsSnapshot)](
					const SOCKADDR_IN6& sender, const char* data, int len) mutable
				{
					if (g_udpStopping.load() || len < 0)
						return;
					auto locked = weakCtx.lock();
					if (!locked)
						return;
					lock_guard<mutex> cl(locked->lock);
					const auto current = weakRemote.lock();
					if (!current || locked->closing.load() || locked->remote != current || current->stopping.load())
						return;
					const auto* source = reinterpret_cast<const sockaddr*>(&sender);
					if (EvaluateUdpIpFilter(source).action != IpFilterAction::Proxy)
					{
						CloseUdpTarget(endpointId, source);
						return;
					}

					DL += static_cast<unsigned long long>(len);
					if (trackConnections.load())
					{
						string senderIp;
						uint16_t senderPort = 0;
						if (FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(&sender), senderIp, senderPort))
							ConnectionTracker::AddUdpDownloadBytes(endpointId, senderIp, senderPort, static_cast<uint64_t>(len));
					}
					PNF_UDP_OPTIONS optPtr = opts.empty() ? nullptr : reinterpret_cast<PNF_UDP_OPTIONS>(opts.data());
					SOCKADDR_IN6 senderCopy = sender;
					nf_udpPostReceive(endpointId, reinterpret_cast<unsigned char*>(&senderCopy), data, len, optPtr);
				};

				auto onClose = [weakCtx, weakRemote, endpointId]()
				{
					const auto locked = weakCtx.lock();
					if (!locked)
						return;
					lock_guard<mutex> cl(locked->lock);
					if (!locked->closing.load() && locked->remote == weakRemote.lock())
						ConnectionTracker::CloseUdpEndpoint(endpointId, "UDP relay disconnected");
				};
				if (!remote->StartAsync(std::move(onPacket), std::move(onClose)))
				{
					remote->Stop();
					{
						lock_guard<mutex> cl(ctx->lock);
						DropQueueLocked(*ctx);
						ctx->scheduled = false;
					}
					if (trackConnections.load())
						ConnectionTracker::CloseUdpEndpoint(ctx->id, "UDP listener start failed");
					return;
				}
			}

			PendingUdpPacket packet;
			{
				lock_guard<mutex> cl(ctx->lock);
				if (ctx->queue.empty() || ctx->closing.load() || g_udpStopping.load())
				{
					if (ctx->closing.load() || g_udpStopping.load())
						DropQueueLocked(*ctx);
					ctx->scheduled = false;
					return;
				}
				packet = std::move(ctx->queue.front());
				ctx->queue.pop_front();
				const size_t sz = packet.payload.size();
				ctx->queuedBytes = ctx->queuedBytes >= sz ? (ctx->queuedBytes - sz) : 0;

				lock_guard<mutex> dl(g_udpDispatchLock);
				if (g_udpTotalPackets > 0)
					--g_udpTotalPackets;
				g_udpTotalBytes = g_udpTotalBytes >= sz ? (g_udpTotalBytes - sz) : 0;
			}

			const auto* target = reinterpret_cast<const sockaddr*>(&packet.target);
			const auto ipDecision = EvaluateUdpIpFilter(target);
			if (ipDecision.action != IpFilterAction::Proxy)
			{
				CloseUdpTarget(ctx->id, target);
				continue;
			}
			packet.matchedRule = ipDecision.matchedRule.empty() ? ctx->matchedRule : ipDecision.matchedRule;
			packet.ruleSource = ipDecision.matchedRule.empty() ? ctx->ruleSource : "IP.Handle";
			int sent = SOCKET_ERROR;
			{
				lock_guard<mutex> sl(remote->sendLock);
				if (!remote->stopping.load())
				{
					sent = remote->Send(&packet.target, packet.payload.data(), static_cast<int>(packet.payload.size()));
				}
			}
			if (sent == static_cast<int>(packet.payload.size()))
			{
				lock_guard<mutex> cl(ctx->lock);
				if (ctx->closing.load() || remote->stopping.load())
					continue;
				UP += static_cast<unsigned long long>(sent);
				if (trackConnections.load())
				{
					ConnectionTracker::ConnectionOpenInfo openInfo{};
					openInfo.protocol = ConnectionTracker::Protocol::Udp;
					openInfo.endpointId = ctx->id;
					openInfo.pid = ctx->pid;
					openInfo.localPort = ctx->localPort.load();
					openInfo.processName = ctx->processName;
					openInfo.processPath = ctx->processPath;
					openInfo.parentName = ctx->parentName;
					if (FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(&packet.target), openInfo.remoteIp, openInfo.remotePort))
					{
						openInfo.matchedRule = !packet.matchedRule.empty() ? packet.matchedRule : ctx->matchedRule;
						openInfo.ruleSource = !packet.ruleSource.empty() ? packet.ruleSource : ctx->ruleSource;
						ConnectionTracker::TouchOrOpenUdpFlow(openInfo, static_cast<uint64_t>(sent));
					}
				}
			}
			else if (sent == SOCKET_ERROR)
			{
				if (packet.payload.size() <= 65507 - 22 && !remote->stopping.load())
					remote->Stop();
				if (remote->stopping.load())
				{
					lock_guard<mutex> cl(ctx->lock);
					DropQueueLocked(*ctx);
					ctx->scheduled = false;
					return;
				}
			}
		}
	}

	void UdpWorkerLoop()
	{
		BoostRelayThread();

		for (;;)
		{
			shared_ptr<UdpContext> ctx;
			{
				unique_lock<mutex> ul(g_udpDispatchLock);
				g_udpDispatchCv.wait(ul, []() { return g_udpStopping.load() || !g_udpDispatchQueue.empty(); });
				if (g_udpStopping.load() && g_udpDispatchQueue.empty())
					break;
				ctx = std::move(g_udpDispatchQueue.front());
				g_udpDispatchQueue.pop_front();
			}

			if (ctx)
				ProcessUdpContext(ctx);
		}
	}

	constexpr int MaxParentDepth = 6;

	struct ProcessCacheEntry
	{
		ProcessInfo info;
		bool bypass = false;
		bool handle = false;
		string matchedRule;
		string ruleSource;
		string parentName;
		bool classified = false;
		HANDLE processHandle = NULL;
	};


	mutex processCacheLock;
	unordered_map<DWORD, ProcessCacheEntry> processCache;
	atomic<uint64_t> g_cacheGeneration{ 0 };

	wstring ConvertIP(PSOCKADDR addr)
	{
		WCHAR buffer[MAX_PATH] = L"";
		DWORD bufferLength = MAX_PATH;

		if (addr->sa_family == AF_INET)
		{
			WSAAddressToStringW(addr, sizeof(SOCKADDR_IN), NULL, buffer, &bufferLength);
		}
		else
		{
			WSAAddressToStringW(addr, sizeof(SOCKADDR_IN6), NULL, buffer, &bufferLength);
		}

		return buffer;
	}

	bool IsKnownProcessName(wstring_view name)
	{
		return !name.empty() && name != L"Unknown";
	}

	wstring GetProcessNameUncached(DWORD id)
	{
		if (id == 0)
		{
			return L"Idle";
		}

		if (id == 4)
		{
			return L"System";
		}

		wchar_t name[1024]{};
		if (!nf_getProcessNameFromKernel(id, name, static_cast<DWORD>(std::size(name))) || !IsKnownProcessName(name))
		{
			if (!nf_getProcessNameW(id, name, static_cast<DWORD>(std::size(name))) || !IsKnownProcessName(name))
			{
				const auto process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, id);
				if (process == NULL)
					return L"Unknown";
				DWORD size = static_cast<DWORD>(std::size(name));
				const bool resolved = QueryFullProcessImageNameW(process, 0, name, &size) && size != 0;
				CloseHandle(process);
				if (!resolved)
					return L"Unknown";
			}
		}

		wchar_t data[1024]{};
		const DWORD len = GetLongPathNameW(name, data, static_cast<DWORD>(std::size(data)));
		if (len > 0 && len < std::size(data))
		{
			return wstring(data, len);
		}

		return name;
	}

	bool TryGetParentProcessId(DWORD id, DWORD& parentId)
	{
		PROCESSENTRY32W process;
		memset(&process, 0, sizeof(process));
		process.dwSize = sizeof(process);

		const auto snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
		if (snapshot == INVALID_HANDLE_VALUE)
			return false;

		bool found = false;
		if (Process32FirstW(snapshot, &process))
		{
			do
			{
				if (process.th32ProcessID == id)
				{
					parentId = process.th32ParentProcessID;
					found = true;
					break;
				}
			} while (Process32NextW(snapshot, &process));
		}

		CloseHandle(snapshot);
		return found;
	}

	struct ProcessBasicInformationRaw
	{
		LONG_PTR ExitStatus;
		PVOID PebBaseAddress;
		ULONG_PTR AffinityMask;
		LONG_PTR BasePriority;
		ULONG_PTR UniqueProcessId;
		ULONG_PTR InheritedFromUniqueProcessId;
	};

	using NtQueryInformationProcessFn = LONG(NTAPI*)(HANDLE, ULONG, PVOID, ULONG, PULONG);

	bool QueryProcessLineage(DWORD id, DWORD& parentId, ULONGLONG& createTime)
	{
		static const auto query = reinterpret_cast<NtQueryInformationProcessFn>(
			GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtQueryInformationProcess"));

		const auto handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, id);
		if (handle == NULL)
			return false;

		bool ok = false;
		FILETIME creation{}, exitTime{}, kernelTime{}, userTime{};
		if (GetProcessTimes(handle, &creation, &exitTime, &kernelTime, &userTime))
		{
			createTime = (static_cast<ULONGLONG>(creation.dwHighDateTime) << 32) | creation.dwLowDateTime;

			ProcessBasicInformationRaw basic{};
			ULONG returned = 0;
			if (query != NULL && query(handle, 0 /* ProcessBasicInformation */, &basic, sizeof(basic), &returned) >= 0)
			{
				parentId = static_cast<DWORD>(basic.InheritedFromUniqueProcessId);
				ok = true;
			}
		}

		CloseHandle(handle);
		return ok;
	}

	bool IsProcessAlive(HANDLE processHandle)
	{
		return processHandle != NULL && WaitForSingleObject(processHandle, 0) == WAIT_TIMEOUT;
	}

	void SweepDeadProcessCacheLocked()
	{
		for (auto it = processCache.begin(); it != processCache.end();)
		{
			if (!IsProcessAlive(it->second.processHandle))
			{
				if (it->second.processHandle != NULL)
					CloseHandle(it->second.processHandle);
				it = processCache.erase(it);
			}
			else
			{
				++it;
			}
		}
	}

	ProcessInfo LoadProcessInfo(DWORD id, bool includeParent, uint64_t& outGeneration)
	{
		if (id == 0)
		{
			lock_guard<mutex> lg(processCacheLock);
			outGeneration = g_cacheGeneration;
			return { L"Idle", 0 };
		}

		if (id == 4)
		{
			lock_guard<mutex> lg(processCacheLock);
			outGeneration = g_cacheGeneration;
			return { L"System", 0 };
		}

		uint64_t generation = 0;
		optional<ProcessInfo> cached;
		{
			lock_guard<mutex> lg(processCacheLock);
			generation = g_cacheGeneration;
			auto it = processCache.find(id);
			if (it != processCache.end())
			{
				if (IsProcessAlive(it->second.processHandle))
				{
					if (!includeParent || (it->second.info.parentLoaded && it->second.info.createTime != 0))
					{
						outGeneration = generation;
						return it->second.info;
					}

					cached = it->second.info;
				}
				else
				{
					CloseHandle(it->second.processHandle);
					processCache.erase(it);
				}
			}
		}

		ProcessInfo info;
		info.name = cached ? cached->name : GetProcessNameUncached(id);
		if (includeParent)
		{
			info.parentLoaded = QueryProcessLineage(id, info.parentId, info.createTime) ||
				TryGetParentProcessId(id, info.parentId);
		}

		const auto processHandle = OpenProcess(SYNCHRONIZE, FALSE, id);
		if (processHandle == NULL)
		{
			info.exited = GetLastError() == ERROR_INVALID_PARAMETER;
			outGeneration = generation;
			return info;
		}
		info.exited = WaitForSingleObject(processHandle, 0) == WAIT_OBJECT_0;
		if (info.exited || !IsKnownProcessName(info.name))
		{
			CloseHandle(processHandle);
			outGeneration = generation;
			return info;
		}

		lock_guard<mutex> lg(processCacheLock);
		if (generation != g_cacheGeneration)
		{
			CloseHandle(processHandle);
			outGeneration = g_cacheGeneration;
			return info;
		}

		outGeneration = generation;
		auto it = processCache.find(id);
		if (it != processCache.end())
		{
			if (IsProcessAlive(it->second.processHandle))
			{
				CloseHandle(processHandle);
				if (info.parentLoaded)
				{
					it->second.info.parentId = info.parentId;
					it->second.info.parentLoaded = true;
				}
				if (info.createTime != 0)
					it->second.info.createTime = info.createTime;
				return it->second.info;
			}

			CloseHandle(it->second.processHandle);
			processCache.erase(it);
		}

		if (processCache.size() >= MaxProcessCacheEntries)
			SweepDeadProcessCacheLocked();

		ProcessCacheEntry entry;
		entry.info = info;
		entry.processHandle = processHandle;
		processCache.emplace(id, move(entry));
		return info;
	}

	bool MatchesAnyRule(const vector<ProcessRuleEntry>& rules, const wstring& name, string& outPattern)
	{
		if (!IsKnownProcessName(name))
		{
			outPattern.clear();
			return false;
		}
		for (const auto& rule : rules)
		{
			if (regex_search(name, rule.regex))
			{
				outPattern = rule.patternUtf8;
				return true;
			}
		}

		outPattern.clear();
		return false;
	}

	ProcessDecision ClassifyProcess(DWORD id)
	{
		uint64_t generation = 0;
		const bool parentEnabled = filterParent.load();
		const auto info = LoadProcessInfo(id, parentEnabled, generation);

		{
			lock_guard<mutex> lg(processCacheLock);
			if (generation == g_cacheGeneration)
			{
				auto it = processCache.find(id);
				if (it != processCache.end() && IsProcessAlive(it->second.processHandle) && it->second.classified)
					return { it->second.info, it->second.bypass, it->second.handle, it->second.matchedRule, it->second.ruleSource, it->second.parentName };
			}
		}

		const auto decision = ClassifyProcessRules(info, parentEnabled, [](DWORD parentId)
		{
			uint64_t parentGeneration = 0;
			return LoadProcessInfo(parentId, true, parentGeneration);
		});

		if (!decision.lookupPending)
		{
			lock_guard<mutex> lg(processCacheLock);
			if (generation == g_cacheGeneration)
			{
				auto it = processCache.find(id);
				if (it != processCache.end() && IsProcessAlive(it->second.processHandle))
				{
					it->second.bypass = decision.bypass;
					it->second.handle = decision.handle;
					it->second.matchedRule = decision.matchedRule;
					it->second.ruleSource = decision.ruleSource;
					it->second.parentName = decision.parentName;
					it->second.classified = true;
				}
			}
		}
		return decision;
	}

	shared_ptr<UdpEndpointMeta> ClassifyUdpEndpoint(DWORD pid, uint16_t localPort)
	{
		const auto generation = g_cacheGeneration.load();
		const auto decision = ClassifyProcess(pid);
		auto meta = make_shared<UdpEndpointMeta>();
		meta->pid = pid;
		meta->localPort = localPort;
		meta->processName = ConnectionTracker::ExtractProcessBaseName(decision.info.name);
		meta->processPath = ConnectionTracker::WideToUtf8(decision.info.name);
		meta->parentName = decision.parentName;
		meta->isHandledProcess = decision.handle && !decision.bypass;
		meta->bypass = decision.bypass;
		meta->lookupPending = decision.lookupPending;
		meta->matchedRule = decision.matchedRule;
		meta->ruleSource = decision.ruleSource;
		meta->generation = generation;
		if (decision.lookupPending)
			meta->retryProcessLookup = chrono::steady_clock::now() + chrono::milliseconds(250);
		const bool unresolved = meta->ruleSource == "Process.Unknown";
		if (!meta->isHandledProcess && trackConnections.load() && (unresolved || trackUnmatched.load()))
		{
			ConnectionTracker::ConnectionEventInput ev{};
			ev.action = unresolved ? ConnectionTracker::EventAction::Error : ConnectionTracker::EventAction::BypassProc;
			if (unresolved)
				ev.detail = "Process or parent lookup failed; waiting to classify UDP socket";
			ev.protocol = ConnectionTracker::Protocol::Udp;
			ev.pid = pid;
			ev.localPort = localPort;
			ev.processName = meta->processName;
			ev.processPath = meta->processPath;
			ev.parentName = meta->parentName;
			ev.matchedRule = meta->matchedRule;
			ev.ruleSource = meta->ruleSource;
			ev.deduplicate = true;
			ConnectionTracker::RecordEvent(ev);
		}
		return meta;
	}

	uint16_t UdpLocalPort(const NF_UDP_CONN_INFO& info)
	{
		return ntohs(reinterpret_cast<const sockaddr_in*>(info.localAddress)->sin_port);
	}

	shared_ptr<UdpContext> GetOrCreateUdpContext(ENDPOINT_ID id, const UdpEndpointMeta& meta)
	{
		lock_guard<mutex> lg(udpContextLock);
		auto it = udpContext.find(id);
		if (it != udpContext.end())
		{
			it->second->localPort = meta.localPort.load();
			return it->second;
		}
		if (udpContext.size() >= MaxUdpContexts)
		{
			for (auto candidate = udpContext.begin(); candidate != udpContext.end(); ++candidate)
			{
				const auto stale = candidate->second;
				lock_guard<mutex> cl(stale->lock);
				if (!stale->scheduled && stale->remote && stale->remote->stopping.load())
				{
					stale->closing = true;
					ConnectionTracker::CloseUdpEndpoint(stale->id, "UDP relay stopped");
					udpContext.erase(candidate);
					break;
				}
			}
			if (udpContext.size() >= MaxUdpContexts)
				return nullptr;
		}

		auto ctx = make_shared<UdpContext>();
		ctx->id = id;
		ctx->pid = meta.pid;
		ctx->localPort = meta.localPort.load();
		ctx->processName = meta.processName;
		ctx->processPath = meta.processPath;
		ctx->parentName = meta.parentName;
		ctx->matchedRule = meta.matchedRule;
		ctx->ruleSource = meta.ruleSource;
		ctx->remote = make_shared<SocksHelper::UDP>();
		udpContext[id] = ctx;
		return ctx;
	}

	void StopUdpContext(const shared_ptr<UdpContext>& ctx)
	{
		shared_ptr<SocksHelper::UDP> remote;
		{
			lock_guard<mutex> cl(ctx->lock);
			ctx->closing = true;
			remote = ctx->remote;
			DropQueueLocked(*ctx);
		}
		if (remote)
			remote->Stop();
	}

	bool RemoveUdpContext(ENDPOINT_ID id)
	{
		shared_ptr<UdpContext> ctx;
		{
			lock_guard<mutex> lg(udpContextLock);
			auto it = udpContext.find(id);
			if (it == udpContext.end())
				return false;
			ctx = std::move(it->second);
			udpContext.erase(it);
		}
		StopUdpContext(ctx);
		return true;
	}

	bool TryGetUdpEndpointMeta(ENDPOINT_ID id, shared_ptr<UdpEndpointMeta>& meta)
	{
		lock_guard<mutex> lg(g_udpMetaLock);
		auto it = g_udpMeta.find(id);
		if (it == g_udpMeta.end())
		{
			NF_UDP_CONN_INFO info{};
			if (nf_getUDPConnInfo(id, &info) != NF_STATUS_SUCCESS)
				return false;
			if (info.processId == 0 || info.processId == 4 || info.processId == CurrentID)
			{
				nf_udpDisableFiltering(id);
				return true;
			}
			it = g_udpMeta.emplace(id, ClassifyUdpEndpoint(info.processId, UdpLocalPort(info))).first;
		}
		if (it->second->generation != g_cacheGeneration.load() ||
			chrono::steady_clock::now() >= it->second->retryProcessLookup)
		{
			const auto previous = it->second;
			it->second = ClassifyUdpEndpoint(previous->pid, previous->localPort.load());
			if (previous->isHandledProcess &&
				(!it->second->isHandledProcess || previous->matchedRule != it->second->matchedRule ||
				 previous->ruleSource != it->second->ruleSource || previous->parentName != it->second->parentName))
			{
				RemoveUdpContext(id);
				ConnectionTracker::CloseUdpEndpoint(id, "Process rules updated");
			}
		}
		meta = it->second;
		if (meta->localPort.load() == 0)
		{
			NF_UDP_CONN_INFO info{};
			if (nf_getUDPConnInfo(id, &info) == NF_STATUS_SUCCESS)
				meta->localPort = UdpLocalPort(info);
		}
		return true;
	}


	bool IsUnresolvedUdpRoute(const UdpEndpointMeta& meta, const unsigned char* target)
	{
		if (!meta.lookupPending)
			return false;
		if (DNSHandler::IsDNS((PSOCKADDR_IN6)target))
		{
			if (!filterDNS.load())
				return false;
			if (meta.ruleSource == "Process.Unknown")
				return true;
			// Global DNS interception also depends on resolving possible process bypass rules.
			shared_lock<shared_mutex> sl(ruleLock);
			return !dnsOnly.load() && !bypassList.empty();
		}
		return meta.ruleSource == "Process.Unknown" && filterUDP.load() &&
			EvaluateUdpIpFilter(reinterpret_cast<const sockaddr*>(target)).action == IpFilterAction::Proxy;
	}

	bool ShouldRedirectUdpDns(const UdpEndpointMeta& meta)
	{
		return filterDNS.load() && !meta.bypass &&
			(meta.isHandledProcess || !dnsOnly.load());
	}

}

ProcessDecision ClassifyProcessRules(const ProcessInfo& info, bool parentEnabled,
	const function<ProcessInfo(DWORD)>& loadParent)
{
	ProcessDecision decision{};
	decision.info = info;
	bool hasHandleRules = false;
	auto match = [&](const wstring& name, const char* bypassSource, const char* handleSource)
	{
		shared_lock<shared_mutex> sl(ruleLock);
		hasHandleRules = !handleList.empty();
		if (MatchesAnyRule(bypassList, name, decision.matchedRule))
		{
			decision.bypass = true;
			decision.ruleSource = bypassSource;
		}
		else if (MatchesAnyRule(handleList, name, decision.matchedRule))
		{
			decision.handle = true;
			decision.ruleSource = handleSource;
		}
		return decision.bypass || decision.handle;
	};

	if (match(info.name, "Process.Bypass", "Process.Handle"))
		return decision;
	if (!IsKnownProcessName(info.name))
		decision.lookupPending = true;
	else if (parentEnabled)
	{
		auto child = info;
		for (int depth = 0; depth < MaxParentDepth; ++depth)
		{
			if (!child.parentLoaded)
			{
				decision.lookupPending = !child.exited;
				break;
			}
			if (child.parentId == 0 || child.parentId == 4)
				break;
			const auto parent = loadParent(child.parentId);
			const bool lineageKnown = child.createTime != 0 && parent.createTime != 0;
			if (parent.exited || (lineageKnown && parent.createTime > child.createTime))
				break;
			if (!IsKnownProcessName(parent.name))
			{
				decision.lookupPending = true;
				break;
			}
			const bool matched = match(parent.name, "Parent.Bypass", "Parent.Handle");
			if (!lineageKnown)
			{
				// A parent PID alone cannot establish an inherited rule or a deeper lineage.
				decision.lookupPending = matched || !parent.parentLoaded || (parent.parentId != 0 && parent.parentId != 4);
				decision.bypass = false;
				decision.handle = false;
				decision.matchedRule.clear();
				decision.ruleSource.clear();
				break;
			}
			if (matched)
			{
				decision.parentName = ConnectionTracker::ExtractProcessBaseName(parent.name);
				return decision;
			}
			child = parent;
		}
	}
	decision.ruleSource = decision.lookupPending && hasHandleRules ? "Process.Unknown" : "Process.Unmatched";
	return decision;
}

void eh_clearProcessCache()
{
	lock_guard<mutex> lg(processCacheLock);
	++g_cacheGeneration;
	for (auto& [id, entry] : processCache)
	{
		UNREFERENCED_PARAMETER(id);
		if (entry.processHandle != NULL)
			CloseHandle(entry.processHandle);
	}
	processCache.clear();
}

bool eh_init()
{
	eh_clearProcessCache();
	{
		lock_guard<mutex> lg(g_udpMetaLock);
		g_udpMeta.clear();
	}
	ConnectionTracker::ResetActive();
	CurrentID = GetCurrentProcessId();

	if (!IocpPool::Init())
		return false;

	if (!IPEventHandler::INIT())
	{
		IocpPool::Shutdown();
		return false;
	}

	if (!DNSHandler::INIT())
	{
		IPEventHandler::FREE();
		IocpPool::Shutdown();
		return false;
	}

	if (!TCPHandler::INIT())
	{
		DNSHandler::FREE();
		IPEventHandler::FREE();
		IocpPool::Shutdown();
		return false;
	}

	g_udpStopping = false;
	const unsigned hw = thread::hardware_concurrency();
	const unsigned workerCount = (std::clamp)(hw == 0 ? 2u : hw, 2u, 4u);
	try
	{
		g_udpWorkers.reserve(workerCount);
		for (unsigned i = 0; i < workerCount; ++i)
			g_udpWorkers.emplace_back(UdpWorkerLoop);
	}
	catch (...)
	{
		eh_free();
		return false;
	}

	return true;
}

void eh_free()
{
	g_udpStopping = true;
	g_udpDispatchCv.notify_all();

	eh_closeAllUdpFlows();

	for (auto& w : g_udpWorkers)
	{
		if (w.joinable())
			w.join();
	}
	g_udpWorkers.clear();

	{
		lock_guard<mutex> dl(g_udpDispatchLock);
		g_udpDispatchQueue.clear();
		g_udpTotalPackets = 0;
		g_udpTotalBytes = 0;
	}

	TCPHandler::FREE();
	DNSHandler::FREE();
	IPEventHandler::FREE();
	SocksHelper::UDP::WaitAllIoDrained();
	IocpPool::Shutdown();
	eh_clearProcessCache();
	{
		lock_guard<mutex> lg(g_udpMetaLock);
		g_udpMeta.clear();
	}
	ConnectionTracker::OnRedirectorStopped();
	RuleResetTransaction();

	UP = 0;
	DL = 0;
}

bool eh_closeUdpFlow(ENDPOINT_ID id, uint64_t connId)
{
	UNREFERENCED_PARAMETER(connId);
	return RemoveUdpContext(id);
}

void eh_closeAllUdpFlows()
{
	map<ENDPOINT_ID, shared_ptr<UdpContext>> connections;
	{
		lock_guard<mutex> lg(udpContextLock);
		connections.swap(udpContext);
	}
	for (const auto& [id, ctx] : connections)
	{
		UNREFERENCED_PARAMETER(id);
		StopUdpContext(ctx);
	}
}

void threadStart()
{
}

void threadEnd()
{
}

void tcpConnectRequest(ENDPOINT_ID id, PNF_TCP_CONN_INFO info)
{
	if (info == nullptr || info->processId == 0 || info->processId == 4 || CurrentID == info->processId)
	{
		nf_tcpDisableFiltering(id);
		return;
	}

	if (!filterTCP.load())
	{
		nf_tcpDisableFiltering(id);

		REDIRECTOR_TRACE_W("[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][!filterTCP] " << ClassifyProcess(info->processId).info.name);
		return;
	}

	const USHORT listenPort = tcpListen.load();
	if (listenPort == 0)
	{
		nf_tcpDisableFiltering(id);
		return;
	}

	const auto decision = ClassifyProcess(info->processId);
	const bool validFamily = (info->ip_family == AF_INET || info->ip_family == AF_INET6);

	auto emitBypassProc = [&](const char* fallbackSource)
	{
		if (!trackConnections.load() || !trackUnmatched.load())
			return;
		ConnectionTracker::ConnectionEventInput ev{};
		ev.action = ConnectionTracker::EventAction::BypassProc;
		ev.protocol = ConnectionTracker::Protocol::Tcp;
		ev.pid = info->processId;
		ev.processName = ConnectionTracker::ExtractProcessBaseName(decision.info.name);
		ev.processPath = ConnectionTracker::WideToUtf8(decision.info.name);
		ev.parentName = decision.parentName;
		ev.matchedRule = decision.matchedRule;
		ev.ruleSource = !decision.ruleSource.empty() ? decision.ruleSource : fallbackSource;
		if (validFamily)
		{
			SOCKADDR_IN6 rawRemote{};
			const size_t sz = info->ip_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
			memcpy(&rawRemote, info->remoteAddress, sz);
			FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(&rawRemote), ev.remoteIp, ev.remotePort);
		}
		ev.deduplicate = true;
		ConnectionTracker::RecordEvent(ev);
	};

	if (decision.ruleSource == "Process.Unknown")
	{
		if (validFamily && EvaluateUdpIpFilter(reinterpret_cast<const sockaddr*>(info->remoteAddress)).action != IpFilterAction::Proxy)
		{
			nf_tcpDisableFiltering(id);
			return;
		}
		info->filteringFlag = NF_BLOCK;
		if (trackConnections.load())
		{
			ConnectionTracker::ConnectionEventInput ev{};
			ev.action = ConnectionTracker::EventAction::Error;
			ev.protocol = ConnectionTracker::Protocol::Tcp;
			ev.pid = info->processId;
			ev.processName = ConnectionTracker::ExtractProcessBaseName(decision.info.name);
			ev.processPath = ConnectionTracker::WideToUtf8(decision.info.name);
			ev.ruleSource = decision.ruleSource;
			ev.detail = "Process or parent lookup failed; TCP connection blocked";
			ev.deduplicate = true;
			if (validFamily)
				FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(info->remoteAddress), ev.remoteIp, ev.remotePort);
			ConnectionTracker::RecordEvent(ev);
		}
		return;
	}

	if (decision.bypass)
	{
		nf_tcpDisableFiltering(id);
		emitBypassProc("Process.Bypass");

		REDIRECTOR_TRACE_W("[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][checkBypassName] " << decision.info.name);
		return;
	}

	if (!decision.handle)
	{
		nf_tcpDisableFiltering(id);
		emitBypassProc("Process.Unmatched");

		REDIRECTOR_TRACE_W("[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][!checkHandleName] " << decision.info.name);
		return;
	}

	if (!validFamily)
	{
		nf_tcpDisableFiltering(id);

		REDIRECTOR_TRACE_W("[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "][!IPv4 && !IPv6] " << decision.info.name);
		return;
	}

	const size_t addrSize = info->ip_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
	SOCKADDR_IN6 client{};
	memcpy(&client, info->localAddress, addrSize);

	SOCKADDR_IN6 remote{};
	memcpy(&remote, info->remoteAddress, addrSize);

	IpFilterDecision ipDecision{};
	{
		shared_lock<shared_mutex> sl(ruleLock);
		ipDecision = EvaluateIpFilter(reinterpret_cast<const sockaddr*>(&remote), bypassIpList, handleIpList);
	}

	if (ipDecision.action != IpFilterAction::Proxy)
	{
		nf_tcpDisableFiltering(id);
		if (trackConnections.load())
		{
			ConnectionTracker::ConnectionEventInput ev{};
			ev.action = ConnectionTracker::EventAction::BypassIp;
			ev.protocol = ConnectionTracker::Protocol::Tcp;
			ev.pid = info->processId;
			ev.processName = ConnectionTracker::ExtractProcessBaseName(decision.info.name);
			ev.processPath = ConnectionTracker::WideToUtf8(decision.info.name);
			ev.parentName = decision.parentName;
			FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(&remote), ev.remoteIp, ev.remotePort);
			if (ipDecision.action == IpFilterAction::BypassByRule)
			{
				ev.matchedRule = ipDecision.matchedRule;
				ev.ruleSource = "IP.Bypass";
			}
			else
			{
				ev.matchedRule = "!HandleIPs";
				ev.ruleSource = "IP.Handle";
			}
			ev.deduplicate = true;
			ConnectionTracker::RecordEvent(ev);
		}
		return;
	}

	if (info->ip_family == AF_INET)
	{
		auto addr = (PSOCKADDR_IN)info->remoteAddress;
		addr->sin_family = AF_INET;
		addr->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		addr->sin_port = listenPort;
	}

	if (info->ip_family == AF_INET6)
	{
		auto addr = (PSOCKADDR_IN6)info->remoteAddress;
		IN6ADDR_SETLOOPBACK(addr);
		addr->sin6_port = listenPort;
	}

	uint64_t connId = 0;
	if (trackConnections.load())
	{
		ConnectionTracker::ConnectionOpenInfo openInfo{};
		openInfo.protocol = ConnectionTracker::Protocol::Tcp;
		openInfo.endpointId = id;
		openInfo.pid = info->processId;
		openInfo.processName = ConnectionTracker::ExtractProcessBaseName(decision.info.name);
		openInfo.processPath = ConnectionTracker::WideToUtf8(decision.info.name);
		openInfo.parentName = decision.parentName;
		FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(&remote), openInfo.remoteIp, openInfo.remotePort);
		if (!ipDecision.matchedRule.empty())
		{
			openInfo.matchedRule = ipDecision.matchedRule;
			openInfo.ruleSource = "IP.Handle";
		}
		else
		{
			openInfo.matchedRule = decision.matchedRule;
			openInfo.ruleSource = decision.ruleSource;
		}
		connId = ConnectionTracker::OpenTcpConnection(openInfo);
	}

	TCPHandler::CreateHandler(id, client, remote, connId);
	REDIRECTOR_TRACE_W("[Redirector][EventHandler][tcpConnectRequest][" << id << "][" << info->processId << "] " << ConvertIP((PSOCKADDR)&client) << " -> " << ConvertIP((PSOCKADDR)&remote));
}

void tcpConnected(ENDPOINT_ID id, PNF_TCP_CONN_INFO info)
{
	UNREFERENCED_PARAMETER(id);
	UNREFERENCED_PARAMETER(info);

	REDIRECTOR_TRACE_W("[Redirector][EventHandler][tcpConnected][" << id << "][" << info->processId << "][" << ConvertIP((PSOCKADDR)info->remoteAddress) << "] " << ClassifyProcess(info->processId).info.name);
}

void tcpCanSend(ENDPOINT_ID id)
{
	UNREFERENCED_PARAMETER(id);
}

void tcpSend(ENDPOINT_ID id, const char* buffer, int length)
{
	UP += length;

	nf_tcpPostSend(id, buffer, length);
}

void tcpCanReceive(ENDPOINT_ID id)
{
	UNREFERENCED_PARAMETER(id);
}

void tcpReceive(ENDPOINT_ID id, const char* buffer, int length)
{
	DL += length;

	nf_tcpPostReceive(id, buffer, length);
}

void tcpClosed(ENDPOINT_ID id, PNF_TCP_CONN_INFO info)
{
	if (info != nullptr)
	{
		const size_t addrSize = info->ip_family == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
		SOCKADDR_IN6 client{};
		if (info->ip_family == AF_INET || info->ip_family == AF_INET6)
		{
			memcpy(&client, info->localAddress, addrSize);
			TCPHandler::DeleteHandler(id, client);
		}
		REDIRECTOR_TRACE("[Redirector][EventHandler][tcpClosed][%llu][%lu]\n", id, info->processId);
	}
}

void udpCreated(ENDPOINT_ID id, PNF_UDP_CONN_INFO info)
{
	if (info == nullptr)
		return;
	if (info->processId == 0 || info->processId == 4 || CurrentID == info->processId)
	{
		nf_udpDisableFiltering(id);
		return;
	}

	const bool udpEnabled = filterUDP.load();
	const bool dnsEnabled = filterDNS.load();
	if (!udpEnabled && !dnsEnabled)
	{
		nf_udpDisableFiltering(id);
		return;
	}

	auto meta = ClassifyUdpEndpoint(info->processId, UdpLocalPort(*info));
	{
		lock_guard<mutex> lg(g_udpMetaLock);
		g_udpMeta[id] = meta;
	}
	// Keep filtering for hot rules; allocate a relay only on the first proxied send.
}

void udpConnectRequest(ENDPOINT_ID id, PNF_UDP_CONN_REQUEST info)
{
	UNREFERENCED_PARAMETER(id);
	UNREFERENCED_PARAMETER(info);
}

void udpCanSend(ENDPOINT_ID id)
{
	UNREFERENCED_PARAMETER(id);
}

void udpSend(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options)
{
	if (target == nullptr || length < 0)
		return;

	const auto targetFamily = reinterpret_cast<const SOCKADDR*>(target)->sa_family;
	if (targetFamily != AF_INET && targetFamily != AF_INET6)
		return;

	shared_ptr<UdpEndpointMeta> meta;
	if (!TryGetUdpEndpointMeta(id, meta))
		return;
	if (!meta)
	{
		nf_udpPostSend(id, target, buffer, length, options);
		return;
	}

	if (IsUnresolvedUdpRoute(*meta, target))
		return;

	if (DNSHandler::IsDNS((PSOCKADDR_IN6)target))
	{
		const bool redirectDns = ShouldRedirectUdpDns(*meta);
		const bool proxiedDns = redirectDns && dnsProx.load();
		if (redirectDns)
		{
			if (proxiedDns)
				UP += length;
			DNSHandler::CreateHandler(id, (PSOCKADDR_IN6)target, buffer, length, options);
		}
		else
			nf_udpPostSend(id, target, buffer, length, options);

		if (trackConnections.load() && (meta->isHandledProcess || trackUnmatched.load()))
		{
			ConnectionTracker::ConnectionEventInput ev{};
			ev.action = proxiedDns ? ConnectionTracker::EventAction::DnsProxy : ConnectionTracker::EventAction::DnsDirect;
			ev.protocol = ConnectionTracker::Protocol::Udp;
			ev.pid = meta->pid;
			ev.localPort = meta->localPort.load();
			ev.processName = meta->processName;
			ev.processPath = meta->processPath;
			ev.parentName = meta->parentName;
			ev.matchedRule = "DNS";
			ev.ruleSource = proxiedDns ? "DNS.Proxy" : "DNS.Direct";
			ev.deduplicate = true;
			FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(target), ev.remoteIp, ev.remotePort);
			ConnectionTracker::RecordEvent(ev);
		}
		return;
	}

	if (!filterUDP.load() || !meta->isHandledProcess)
	{
		nf_udpPostSend(id, target, buffer, length, options);
		return;
	}

	const auto ipDecision = EvaluateUdpIpFilter(reinterpret_cast<const sockaddr*>(target));

	if (ipDecision.action != IpFilterAction::Proxy)
	{
		CloseUdpTarget(id, reinterpret_cast<const sockaddr*>(target));
		nf_udpPostSend(id, target, buffer, length, options);
		if (trackConnections.load())
		{
			ConnectionTracker::ConnectionEventInput ev{};
			ev.action = ConnectionTracker::EventAction::BypassIp;
			ev.protocol = ConnectionTracker::Protocol::Udp;
			ev.pid = meta->pid;
			ev.localPort = meta->localPort.load();
			ev.processName = meta->processName;
			ev.processPath = meta->processPath;
			ev.parentName = meta->parentName;
			FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(target), ev.remoteIp, ev.remotePort);
			if (ipDecision.action == IpFilterAction::BypassByRule)
			{
				ev.matchedRule = ipDecision.matchedRule;
				ev.ruleSource = "IP.Bypass";
			}
			else
			{
				ev.matchedRule = "!HandleIPs";
				ev.ruleSource = "IP.Handle";
			}
			ev.deduplicate = true;
			ConnectionTracker::RecordEvent(ev);
		}
		return;
	}

	const auto ctx = GetOrCreateUdpContext(id, *meta);
	if (!ctx)
	{
		if (trackConnections.load())
		{
			ConnectionTracker::ConnectionEventInput ev{};
			ev.action = ConnectionTracker::EventAction::Error;
			ev.protocol = ConnectionTracker::Protocol::Udp;
			ev.pid = meta->pid;
			ev.localPort = meta->localPort.load();
			ev.processName = meta->processName;
			ev.processPath = meta->processPath;
			ev.parentName = meta->parentName;
			ev.matchedRule = meta->matchedRule;
			ev.ruleSource = meta->ruleSource;
			ev.detail = "UDP relay context limit reached";
			ev.deduplicate = true;
			FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(target), ev.remoteIp, ev.remotePort);
			ConnectionTracker::RecordEvent(ev);
		}
		return;
	}

	const string effectiveRule = !ipDecision.matchedRule.empty() ? ipDecision.matchedRule : meta->matchedRule;
	const string effectiveSource = !ipDecision.matchedRule.empty() ? string("IP.Handle") : meta->ruleSource;

	shared_ptr<SocksHelper::UDP> fastRemote;
	bool enqueue = false;
	bool shouldNotify = false;
	{
		lock_guard<mutex> cl(ctx->lock);
		if (ctx->closing.load() || g_udpStopping.load())
			return;

		if (!ctx->optionsCaptured && options != nullptr)
		{
			ctx->options = CopyUdpOptions(options);
			ctx->optionsCaptured = true;
		}

		if (ctx->remote && ctx->remote->ready.load() && !ctx->remote->stopping.load() && ctx->queue.empty() && !ctx->scheduled)
		{
			fastRemote = ctx->remote;
		}
		else
		{
			if (ctx->remote && ctx->remote->stopping.load() && !ctx->remote->CanRetry())
				return;

			const size_t packetBytes = static_cast<size_t>(length);
			if (ctx->queue.size() < MaxUdpPacketsPerEndpoint)
			{
				bool withinGlobal = false;
				{
					lock_guard<mutex> dl(g_udpDispatchLock);
					if (g_udpTotalPackets < MaxUdpTotalPackets &&
						g_udpTotalBytes + packetBytes <= MaxUdpTotalBytes)
					{
						++g_udpTotalPackets;
						g_udpTotalBytes += packetBytes;
						withinGlobal = true;
					}
				}

				if (withinGlobal)
				{
					PendingUdpPacket pkt;
					const size_t targetSize = targetFamily == AF_INET ? sizeof(SOCKADDR_IN) : sizeof(SOCKADDR_IN6);
					memcpy(&pkt.target, target, targetSize);
					if (length > 0 && buffer != nullptr)
						pkt.payload.assign(buffer, buffer + length);
					pkt.matchedRule = effectiveRule;
					pkt.ruleSource = effectiveSource;
					ctx->queue.push_back(std::move(pkt));
					ctx->queuedBytes += packetBytes;
					enqueue = true;

					if (!ctx->scheduled)
					{
						ctx->scheduled = true;
						shouldNotify = true;
					}
				}
			}
		}
	}

	if (fastRemote)
	{
		int sent = SOCKET_ERROR;
		{
			lock_guard<mutex> sl(fastRemote->sendLock);
			if (!fastRemote->stopping.load())
				sent = fastRemote->Send((PSOCKADDR_IN6)target, buffer, length);
		}
		if (sent == length)
		{
			lock_guard<mutex> cl(ctx->lock);
			if (ctx->closing.load() || fastRemote->stopping.load())
				return;
			UP += length;
			if (trackConnections.load())
			{
				ConnectionTracker::ConnectionOpenInfo openInfo{};
				openInfo.protocol = ConnectionTracker::Protocol::Udp;
				openInfo.endpointId = id;
				openInfo.pid = ctx->pid;
				openInfo.localPort = ctx->localPort.load();
				openInfo.processName = ctx->processName;
				openInfo.processPath = ctx->processPath;
				openInfo.parentName = ctx->parentName;
				if (FormatNormalizedIpPort(reinterpret_cast<const sockaddr*>(target), openInfo.remoteIp, openInfo.remotePort))
				{
					openInfo.matchedRule = effectiveRule;
					openInfo.ruleSource = effectiveSource;
					ConnectionTracker::TouchOrOpenUdpFlow(openInfo, static_cast<uint64_t>(sent));
				}
			}
		}
		else if (sent == SOCKET_ERROR && length <= 65507 - 22 && !fastRemote->stopping.load())
			fastRemote->Stop();
		return;
	}

	if (enqueue && shouldNotify)
	{
		{
			lock_guard<mutex> dl(g_udpDispatchLock);
			if (!g_udpStopping.load())
				g_udpDispatchQueue.push_back(std::move(ctx));
		}
		g_udpDispatchCv.notify_one();
	}
}

void udpCanReceive(ENDPOINT_ID id)
{
	UNREFERENCED_PARAMETER(id);
}

void udpReceive(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options)
{
	if (target == nullptr || length < 0)
		return;
	const auto* address = reinterpret_cast<const sockaddr*>(target);
	if (address->sa_family != AF_INET && address->sa_family != AF_INET6)
		return;

	shared_ptr<UdpEndpointMeta> meta;
	if (!TryGetUdpEndpointMeta(id, meta))
		return;
	if (meta)
	{
		if (IsUnresolvedUdpRoute(*meta, target))
			return;
		if (DNSHandler::IsDNS((PSOCKADDR_IN6)target))
		{
			if (ShouldRedirectUdpDns(*meta))
				return;
		}
		else if (filterUDP.load() && meta->isHandledProcess)
		{
			if (EvaluateUdpIpFilter(address).action == IpFilterAction::Proxy)
				return;
			CloseUdpTarget(id, address);
		}
	}
	// SOCKS and intercepted DNS replies are injected directly by their handlers.
	nf_udpPostReceive(id, target, buffer, length, options);
}

void udpClosed(ENDPOINT_ID id, PNF_UDP_CONN_INFO info)
{
	UNREFERENCED_PARAMETER(info);

	REDIRECTOR_TRACE("[Redirector][EventHandler][udpClosed][%llu]\n", id);

	{
		lock_guard<mutex> mlg(g_udpMetaLock);
		g_udpMeta.erase(id);
	}

	RemoveUdpContext(id);

	ConnectionTracker::CloseUdpEndpoint(id, "Socket closed");
}
