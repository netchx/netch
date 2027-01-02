#include "../Based.h"
#include "../DNSHandler.h"
#include "../EventHandler.h"
#include "../IocpPool.h"
#include "../IPEventHandler.h"
#include "../SocksHelper.h"
#include "../TCPHandler.h"
#include "../Utils.h"

#include <cassert>
#include <cstring>
#include <limits>

extern "C" {
	BOOL __cdecl aio_dial(int name, LPWSTR value);
	BOOL __cdecl aio_init();
	BOOL __cdecl aio_init_ex(InitError* result);
	void __cdecl aio_free();
	ULONG64 __cdecl aio_getUP();
	ULONG64 __cdecl aio_getDL();
	int __cdecl aio_getConnectionsJson(char* buffer, int capacity);
	int __cdecl aio_drainConnectionEventsJson(ULONG64 afterSeq, char* buffer, int capacity);
	BOOL __cdecl aio_closeConnection(ULONG64 connId);
	void __cdecl aio_closeAllConnections();
	void __cdecl aio_clearClosedConnections();
}

extern atomic<USHORT> tcpListen;

namespace
{
	mutex g_mockLock;
	condition_variable g_mockCv;

	NF_STATUS g_mockNfInitStatus = NF_STATUS_SUCCESS;
	vector<NF_RULE> g_mockRules;
	size_t g_mockFailedRule = 0;
	int g_mockRulesDeleted = 0;
	bool g_mockNfInitialized = false;
	vector<ENDPOINT_ID> g_disabledTcpEndpoints;
	vector<ENDPOINT_ID> g_disabledUdpEndpoints;
	int g_directUdpSends = 0;
	unordered_map<ENDPOINT_ID, NF_UDP_CONN_INFO> g_mockUdpInfo;

	struct CapturedUdpReceive
	{
		ENDPOINT_ID id = 0;
		SOCKADDR_STORAGE remote{};
		vector<char> payload;
		vector<char> options;
	};
	vector<CapturedUdpReceive> g_udpReceives;

	struct CapturedIpReceive
	{
		vector<char> packet;
		NF_IP_PACKET_OPTIONS options{};
		chrono::steady_clock::time_point receivedAt;
	};
	vector<CapturedIpReceive> g_ipReceives;

	wstring g_mockProcessName = L"C:\\Games\\game.exe";
	unordered_map<DWORD, wstring> g_mockProcessNames;

	void ResetMocks()
	{
		lock_guard<mutex> lg(g_mockLock);
		g_mockNfInitStatus = NF_STATUS_SUCCESS;
		g_mockRules.clear();
		g_mockFailedRule = 0;
		g_mockRulesDeleted = 0;
		g_mockNfInitialized = false;
		g_disabledTcpEndpoints.clear();
		g_disabledUdpEndpoints.clear();
		g_directUdpSends = 0;
		g_mockUdpInfo.clear();
		g_udpReceives.clear();
		g_ipReceives.clear();
		g_mockProcessName = L"C:\\Games\\game.exe";
		g_mockProcessNames.clear();
	}
}

extern "C" {
	NF_STATUS __cdecl nf_init(const char* driverName, NF_EventHandler* pHandler)
	{
		UNREFERENCED_PARAMETER(driverName);
		UNREFERENCED_PARAMETER(pHandler);
		lock_guard<mutex> lg(g_mockLock);
		if (g_mockNfInitStatus != NF_STATUS_SUCCESS)
			return g_mockNfInitStatus;
		g_mockRules.clear();
		g_mockNfInitialized = true;
		return NF_STATUS_SUCCESS;
	}

	void __cdecl nf_free()
	{
		lock_guard<mutex> lg(g_mockLock);
		g_mockNfInitialized = false;
	}

	NF_STATUS __cdecl nf_registerDriver(const char* driverName)
	{
		UNREFERENCED_PARAMETER(driverName);
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_unRegisterDriver(const char* driverName)
	{
		UNREFERENCED_PARAMETER(driverName);
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_tcpPostSend(ENDPOINT_ID id, const char* buf, int len)
	{
		UNREFERENCED_PARAMETER(id);
		UNREFERENCED_PARAMETER(buf);
		UNREFERENCED_PARAMETER(len);
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_tcpPostReceive(ENDPOINT_ID id, const char* buf, int len)
	{
		UNREFERENCED_PARAMETER(id);
		UNREFERENCED_PARAMETER(buf);
		UNREFERENCED_PARAMETER(len);
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_tcpDisableFiltering(ENDPOINT_ID id)
	{
		lock_guard<mutex> lg(g_mockLock);
		g_disabledTcpEndpoints.push_back(id);
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_udpPostSend(ENDPOINT_ID id, const unsigned char* remoteAddress, const char* buf, int len, PNF_UDP_OPTIONS options)
	{
		UNREFERENCED_PARAMETER(id);
		UNREFERENCED_PARAMETER(remoteAddress);
		UNREFERENCED_PARAMETER(buf);
		UNREFERENCED_PARAMETER(len);
		UNREFERENCED_PARAMETER(options);
		lock_guard<mutex> lg(g_mockLock);
		++g_directUdpSends;
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_udpPostReceive(ENDPOINT_ID id, const unsigned char* remoteAddress, const char* buf, int len, PNF_UDP_OPTIONS options)
	{
		CapturedUdpReceive cap;
		cap.id = id;
		if (remoteAddress != nullptr)
			memcpy(&cap.remote, remoteAddress, sizeof(SOCKADDR_IN6));
		if (buf != nullptr && len > 0)
			cap.payload.assign(buf, buf + len);
		if (options != nullptr)
		{
			const size_t optLen = options->optionsLength > 0 ? static_cast<size_t>(options->optionsLength) : 0;
			const size_t total = offsetof(NF_UDP_OPTIONS, options) + optLen;
			cap.options.resize(total);
			memcpy(cap.options.data(), options, total);
		}
		{
			lock_guard<mutex> lg(g_mockLock);
			g_udpReceives.push_back(std::move(cap));
		}
		g_mockCv.notify_all();
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_getUDPConnInfo(ENDPOINT_ID id, PNF_UDP_CONN_INFO info)
	{
		lock_guard<mutex> lg(g_mockLock);
		auto it = g_mockUdpInfo.find(id);
		if (it == g_mockUdpInfo.end())
			return NF_STATUS_FAIL;
		*info = it->second;
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_udpDisableFiltering(ENDPOINT_ID id)
	{
		{
			lock_guard<mutex> lg(g_mockLock);
			g_disabledUdpEndpoints.push_back(id);
		}
		g_mockCv.notify_all();
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_ipPostSend(const char* buf, int len, PNF_IP_PACKET_OPTIONS options)
	{
		UNREFERENCED_PARAMETER(buf);
		UNREFERENCED_PARAMETER(len);
		UNREFERENCED_PARAMETER(options);
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_ipPostReceive(const char* buf, int len, PNF_IP_PACKET_OPTIONS options)
	{
		CapturedIpReceive cap;
		if (buf != nullptr && len > 0)
			cap.packet.assign(buf, buf + len);
		if (options != nullptr)
			cap.options = *options;
		cap.receivedAt = chrono::steady_clock::now();
		{
			lock_guard<mutex> lg(g_mockLock);
			g_ipReceives.push_back(std::move(cap));
		}
		g_mockCv.notify_all();
		return NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_addRule(PNF_RULE pRule, int toHead)
	{
		lock_guard<mutex> lg(g_mockLock);
		g_mockRules.push_back(*pRule);
		return toHead || g_mockRules.size() == g_mockFailedRule ? NF_STATUS_FAIL : NF_STATUS_SUCCESS;
	}

	NF_STATUS __cdecl nf_deleteRules()
	{
		lock_guard<mutex> lg(g_mockLock);
		++g_mockRulesDeleted;
		return NF_STATUS_SUCCESS;
	}

	BOOL __cdecl nf_getProcessNameW(DWORD processId, wchar_t* buf, DWORD len)
	{
		if (buf == nullptr || len == 0)
			return FALSE;
		wstring procName;
		{
			lock_guard<mutex> lg(g_mockLock);
			const auto it = g_mockProcessNames.find(processId);
			procName = it == g_mockProcessNames.end() ? g_mockProcessName : it->second;
		}
		wcsncpy_s(buf, len, procName.c_str(), _TRUNCATE);
		return TRUE;
	}

	BOOL __cdecl nf_getProcessNameFromKernel(DWORD processId, wchar_t* buf, DWORD len)
	{
		return nf_getProcessNameW(processId, buf, len);
	}

	void __cdecl nf_adjustProcessPriviledges()
	{
	}

	void __cdecl nf_setIPEventHandler(NF_IPEventHandler* pHandler)
	{
		UNREFERENCED_PARAMETER(pHandler);
	}
}

namespace
{
#define CHECK(cond) do { if (!(cond)) { fprintf(stderr, "CHECK FAILED at line %d: %s\n", __LINE__, #cond); abort(); } } while (0)

	bool SendAllSock(SOCKET s, const char* buf, int len)
	{
		int sent = 0;
		while (sent < len)
		{
			const int rc = send(s, buf + sent, len - sent, 0);
			if (rc <= 0)
				return false;
			sent += rc;
		}
		return true;
	}

	bool RecvExactSock(SOCKET s, char* buf, int len)
	{
		int recvd = 0;
		while (recvd < len)
		{
			const int rc = recv(s, buf + recvd, len - recvd, 0);
			if (rc <= 0)
				return false;
			recvd += rc;
		}
		return true;
	}

	USHORT GetBoundPort(SOCKET s)
	{
		SOCKADDR_IN addr{};
		int len = sizeof(addr);
		CHECK(getsockname(s, reinterpret_cast<PSOCKADDR>(&addr), &len) == 0);
		return ntohs(addr.sin_port);
	}

	SOCKET CreateLoopbackTcpListener(USHORT& outPort)
	{
		SOCKET s = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
		CHECK(s != INVALID_SOCKET);
		SOCKADDR_IN addr{};
		addr.sin_family = AF_INET;
		addr.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(s, reinterpret_cast<PSOCKADDR>(&addr), sizeof(addr)) == 0);
		CHECK(listen(s, 16) == 0);
		outPort = GetBoundPort(s);
		return s;
	}

	class MockSocks5Server
	{
	public:
		explicit MockSocks5Server(string user, string pass)
			: user_(std::move(user)), pass_(std::move(pass))
		{
			listener_ = CreateLoopbackTcpListener(port_);
			thread_ = thread([this]() { Run(); });
		}

		~MockSocks5Server()
		{
			Stop();
		}

		USHORT Port() const { return port_; }
		atomic<void(*)()> beforeNextUdpReply{ nullptr };
		atomic<ULONG> lastUdpSource{ 0 };
		atomic<unsigned> udpAssociations{ 0 };

		void Stop()
		{
			if (stopping_.exchange(true))
				return;
			const SOCKET listener = listener_.exchange(INVALID_SOCKET);
			if (listener != INVALID_SOCKET)
				closesocket(listener);
			{
				lock_guard<mutex> lg(sockLock_);
				for (SOCKET s : sockets_)
				{
					shutdown(s, SD_BOTH);
					closesocket(s);
				}
				sockets_.clear();
			}
			if (thread_.joinable())
				thread_.join();
			for (auto& t : clientThreads_)
			{
				if (t.joinable())
					t.join();
			}
			clientThreads_.clear();
		}

	private:
		void TrackSocket(SOCKET s)
		{
			lock_guard<mutex> lg(sockLock_);
			sockets_.push_back(s);
		}

		void CloseTrackedSocket(SOCKET s)
		{
			if (s == INVALID_SOCKET)
				return;
			{
				lock_guard<mutex> lg(sockLock_);
				auto it = find(sockets_.begin(), sockets_.end(), s);
				if (it == sockets_.end())
					return;
				sockets_.erase(it);
			}
			shutdown(s, SD_BOTH);
			closesocket(s);
		}

		void Run()
		{
			while (!stopping_.load())
			{
				const SOCKET listener = listener_.load();
				if (listener == INVALID_SOCKET)
					break;
				SOCKET c = accept(listener, NULL, NULL);
				if (c == INVALID_SOCKET)
					break;
				TrackSocket(c);
				clientThreads_.emplace_back([this, c]() { HandleClient(c); });
			}
		}

		void HandleClient(SOCKET client)
		{
			char hdr[2]{};
			if (!RecvExactSock(client, hdr, 2) || hdr[0] != 0x05)
				return;
			const int nMethods = static_cast<unsigned char>(hdr[1]);
			vector<char> methods(nMethods);
			if (nMethods > 0 && !RecvExactSock(client, methods.data(), nMethods))
				return;

			if (!user_.empty())
			{
				const char methodChoice[2] = { 0x05, 0x02 };
				if (!SendAllSock(client, methodChoice, 2))
					return;
				char authHdr[2]{};
				if (!RecvExactSock(client, authHdr, 2) || authHdr[0] != 0x01)
					return;
				const int ulen = static_cast<unsigned char>(authHdr[1]);
				string u(ulen, '\0');
				if (ulen > 0 && !RecvExactSock(client, u.data(), ulen))
					return;
				char plenByte = 0;
				if (!RecvExactSock(client, &plenByte, 1))
					return;
				const int plen = static_cast<unsigned char>(plenByte);
				string p(plen, '\0');
				if (plen > 0 && !RecvExactSock(client, p.data(), plen))
					return;
				const char authReply[2] = { 0x01, static_cast<char>((u == user_ && p == pass_) ? 0x00 : 0x01) };
				if (!SendAllSock(client, authReply, 2) || authReply[1] != 0x00)
					return;
			}
			else
			{
				const char methodChoice[2] = { 0x05, 0x00 };
				if (!SendAllSock(client, methodChoice, 2))
					return;
			}

			char req[4]{};
			if (!RecvExactSock(client, req, 4) || req[0] != 0x05)
				return;
			SOCKADDR_IN target{};
			target.sin_family = AF_INET;
			if (req[3] == 0x01)
			{
				if (!RecvExactSock(client, reinterpret_cast<char*>(&target.sin_addr), 4))
					return;
				if (!RecvExactSock(client, reinterpret_cast<char*>(&target.sin_port), 2))
					return;
			}
			else
			{
				return;
			}

			if (req[1] == 0x01) // CONNECT
			{
				SOCKET up = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
				if (up == INVALID_SOCKET || connect(up, reinterpret_cast<PSOCKADDR>(&target), sizeof(target)) != 0)
				{
					if (up != INVALID_SOCKET) closesocket(up);
					return;
				}
				TrackSocket(up);

				const char reply[10] = { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 };
				if (!SendAllSock(client, reply, 10))
					return;

				thread tUp([client, up]()
				{
					char buf[8192];
					for (;;)
					{
						const int n = recv(client, buf, sizeof(buf), 0);
						if (n <= 0)
						{
							if (n == 0)
								shutdown(up, SD_SEND);
							break;
						}
						if (!SendAllSock(up, buf, n))
							break;
					}
				});

				char buf[8192];
				for (;;)
				{
					const int n = recv(up, buf, sizeof(buf), 0);
					if (n <= 0)
					{
						if (n == 0)
							shutdown(client, SD_SEND);
						break;
					}
					if (!SendAllSock(client, buf, n))
						break;
				}
				tUp.join();
				return;
			}

			if (req[1] == 0x03) // UDP ASSOCIATE
			{
				++udpAssociations;
				SOCKET relay = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
				CHECK(relay != INVALID_SOCKET);
				SOCKADDR_IN bindAddr{};
				bindAddr.sin_family = AF_INET;
				bindAddr.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
				CHECK(::bind(relay, reinterpret_cast<PSOCKADDR>(&bindAddr), sizeof(bindAddr)) == 0);
				TrackSocket(relay);

				if (const auto beforeReply = beforeNextUdpReply.exchange(nullptr))
					beforeReply();
				const USHORT relayPort = htons(GetBoundPort(relay));
				char reply[10] = { 0x05, 0x00, 0x00, 0x01, 127, 0, 0, 1, 0, 0 };
				memcpy(reply + 8, &relayPort, 2);
				if (!SendAllSock(client, reply, 10))
					return;

				thread udpLoop([this, relay]()
				{
					SOCKET outUdp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
					if (outUdp == INVALID_SOCKET)
						return;
					SOCKADDR_IN any{};
					any.sin_family = AF_INET;
					any.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
					::bind(outUdp, reinterpret_cast<PSOCKADDR>(&any), sizeof(any));
					TrackSocket(outUdp);

					char buf[65535];
					while (!stopping_.load())
					{
						SOCKADDR_IN clientFrom{};
						int clientFromLen = sizeof(clientFrom);
						const int n = recvfrom(relay, buf, sizeof(buf), 0, reinterpret_cast<PSOCKADDR>(&clientFrom), &clientFromLen);
						if (n <= 10)
						{
							if (n <= 0) break;
							continue;
						}
						if (buf[3] != 0x01)
							continue;
						lastUdpSource = ntohl(clientFrom.sin_addr.S_un.S_addr);

						SOCKADDR_IN dest{};
						dest.sin_family = AF_INET;
						memcpy(&dest.sin_addr, buf + 4, 4);
						memcpy(&dest.sin_port, buf + 8, 2);

						sendto(outUdp, buf + 10, n - 10, 0, reinterpret_cast<PSOCKADDR>(&dest), sizeof(dest));

						char respBuf[65535];
						SOCKADDR_IN remoteFrom{};
						int remoteFromLen = sizeof(remoteFrom);
						const int rn = recvfrom(outUdp, respBuf + 10, static_cast<int>(sizeof(respBuf) - 10), 0,
							reinterpret_cast<PSOCKADDR>(&remoteFrom), &remoteFromLen);
						if (rn > 0)
						{
							memset(respBuf, 0, 10);
							respBuf[3] = 0x01;
							memcpy(respBuf + 4, &remoteFrom.sin_addr, 4);
							memcpy(respBuf + 8, &remoteFrom.sin_port, 2);
							sendto(relay, respBuf, rn + 10, 0, reinterpret_cast<PSOCKADDR>(&clientFrom), clientFromLen);
						}
					}
				});

				char ctrlBuf[16];
				while (recv(client, ctrlBuf, sizeof(ctrlBuf), 0) > 0) {}
				CloseTrackedSocket(relay);
				udpLoop.join();
			}
		}

		string user_;
		string pass_;
		atomic<SOCKET> listener_{ INVALID_SOCKET };
		USHORT port_ = 0;
		atomic<bool> stopping_{ false };
		thread thread_;
		vector<thread> clientThreads_;
		mutex sockLock_;
		vector<SOCKET> sockets_;
	};

	void TestDialValidationAndSharedRules()
	{
		ResetMocks();

		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"0")) == TRUE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"25")) == TRUE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"60000")) == TRUE);

		CHECK(aio_dial(AIO_ICMPING, nullptr) == FALSE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"")) == FALSE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"-1")) == FALSE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"60001")) == FALSE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"10ms")) == FALSE);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"abc")) == FALSE);

		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"[invalid")) == FALSE);
		CHECK(aio_dial(AIO_BYPNAME, const_cast<LPWSTR>(L"[invalid")) == FALSE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);

		atomic<bool> stopReaders{ false };
		vector<thread> readers;
		for (int t = 0; t < 4; ++t)
		{
			readers.emplace_back([&]()
			{
				while (!stopReaders.load())
				{
					shared_lock<shared_mutex> sl(ruleLock);
					volatile size_t total = bypassList.size() + handleList.size();
					(void)total;
				}
			});
		}

		for (int i = 0; i < 100; ++i)
		{
			CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"app\\.exe$")) == TRUE);
			CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		}
		stopReaders = true;
		for (auto& r : readers)
			r.join();

		puts("[PASS] TestDialValidationAndSharedRules");
	}

	void CheckInstalledRules()
	{
		size_t index = 0;
		const auto checkAllowed = [&](USHORT family, const string& address, int prefix)
		{
			NF_RULE expected{};
			expected.ip_family = family;
			expected.filteringFlag = NF_ALLOW;
			CHECK(inet_pton(family, address.c_str(), expected.remoteIpAddress) == 1);
			for (int bit = 0; bit < prefix; ++bit)
				expected.remoteIpAddressMask[bit / 8] |= static_cast<unsigned char>(0x80 >> (bit % 8));
			CHECK(index < g_mockRules.size());
			CHECK(memcmp(&g_mockRules[index], &expected, sizeof(expected)) == 0);
			++index;
		};

		checkAllowed(AF_INET, "127.0.0.0", 8);
		checkAllowed(AF_INET6, "::1", 128);
		checkAllowed(AF_INET6, "::ffff:127.0.0.0", 104);
		const pair<const char*, int> intranet[] = {
			{ "10.0.0.0", 8 }, { "100.64.0.0", 10 }, { "169.254.0.0", 16 }, { "172.16.0.0", 12 },
			{ "192.0.0.0", 24 }, { "192.168.0.0", 16 }, { "198.18.0.0", 15 }
		};
		for (const auto& [ip, prefix] : intranet)
			checkAllowed(AF_INET, ip, prefix);
		for (const auto& [ip, prefix] : intranet)
			checkAllowed(AF_INET6, string("::ffff:") + ip, 96 + prefix);
		checkAllowed(AF_INET6, "fe80::", 10);
		checkAllowed(AF_INET6, "fc00::", 7);

		CHECK(g_mockRules.size() == index + 4);
		for (const int protocol : { IPPROTO_TCP, IPPROTO_UDP })
			for (const int family : { AF_INET, AF_INET6 })
			{
				const auto& rule = g_mockRules[index++];
				CHECK(rule.protocol == protocol && rule.ip_family == family);
			}
	}

	void TestAioInitRollbackAndLifecycle()
	{
		ResetMocks();
		g_mockNfInitStatus = NF_STATUS_IO_ERROR;

		CHECK(aio_dial(AIO_FILTERLOOPBACK, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERINTRANET, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERICMP, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(L"5353")) == TRUE);

		InitError error{};
		CHECK(aio_dial(AIO_DNSHOST, const_cast<LPWSTR>(L"invalid")) == TRUE);
		CHECK(aio_init_ex(&error) == FALSE);
		CHECK(strcmp(error.stage, "DNSHandler.address") == 0 && !error.code && !error.rule);
		CHECK(aio_dial(AIO_DNSHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_init_ex(&error) == FALSE);
		CHECK(strcmp(error.stage, "nf_init") == 0 && error.code == NF_STATUS_IO_ERROR && error.rule == 0);
		CHECK(!g_mockNfInitialized);

		g_mockNfInitStatus = NF_STATUS_SUCCESS;
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);
		// Fail the first native and mapped intranet rules, then each UDP rule.
		for (const size_t failedRule : { 4u, 11u, 22u, 23u })
		{
			g_mockFailedRule = failedRule;
			CHECK(aio_init_ex(&error) == FALSE);
			CHECK(strcmp(error.stage, "nf_addRule") == 0 && error.code == NF_STATUS_FAIL);
			CHECK(error.rule == static_cast<int>(failedRule));
			CHECK(!g_mockNfInitialized);
			CheckInstalledRules();
		}
		CHECK(g_mockRulesDeleted == 4);
		g_mockFailedRule = 0;
		CHECK(aio_init_ex(&error) == TRUE);
		CHECK(!error.stage && error.code == 0 && error.rule == 0);
		CHECK(g_mockNfInitialized);
		CheckInstalledRules();
		CHECK(aio_init_ex(&error) == FALSE);
		CHECK(strcmp(error.stage, "already_initialized") == 0);

		aio_free();
		CHECK(!g_mockNfInitialized);
		CHECK(g_mockRulesDeleted == 5);
		CHECK(aio_getUP() == 0);
		CHECK(aio_getDL() == 0);

		puts("[PASS] TestAioInitRollbackAndLifecycle");
	}

	void TestTcpRelayAuthPayloadHalfCloseAndCleanFree()
	{
		InitError initError{};
		ResetMocks();

		// Echo server reading until client half-close FIN, then echoing 256 KiB back + FIN.
		USHORT echoPort = 0;
		SOCKET echoListener = CreateLoopbackTcpListener(echoPort);
		thread echoThread([echoListener]()
		{
			SOCKET c = accept(echoListener, NULL, NULL);
			if (c == INVALID_SOCKET)
				return;
			vector<char> payload;
			char buf[8192];
			for (;;)
			{
				const int n = recv(c, buf, sizeof(buf), 0);
				if (n <= 0)
					break;
				payload.insert(payload.end(), buf, buf + n);
			}
			SendAllSock(c, payload.data(), static_cast<int>(payload.size()));
			shutdown(c, SD_SEND);
			closesocket(c);
		});

		MockSocks5Server socks("user1", "pass1");
		const wstring portStr = to_wstring(socks.Port());
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(portStr.c_str())) == TRUE);
		CHECK(aio_dial(AIO_TGTUSER, const_cast<LPWSTR>(L"user1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPASS, const_cast<LPWSTR>(L"pass1")) == TRUE);

		CHECK(IocpPool::Init(initError));
		CHECK(TCPHandler::INIT(initError));

		SOCKET localClient = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
		CHECK(localClient != INVALID_SOCKET);
		SOCKADDR_IN localBind{};
		localBind.sin_family = AF_INET;
		localBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(localClient, reinterpret_cast<PSOCKADDR>(&localBind), sizeof(localBind)) == 0);

		SOCKADDR_IN6 clientCtx{};
		int clientCtxLen = sizeof(SOCKADDR_IN);
		CHECK(getsockname(localClient, reinterpret_cast<PSOCKADDR>(&clientCtx), &clientCtxLen) == 0);

		SOCKADDR_IN6 targetCtx{};
		auto* target4 = reinterpret_cast<SOCKADDR_IN*>(&targetCtx);
		target4->sin_family = AF_INET;
		target4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		target4->sin_port = htons(echoPort);
		TCPHandler::CreateHandler(1, clientCtx, targetCtx);

		SOCKADDR_IN proxyListenAddr{};
		proxyListenAddr.sin_family = AF_INET;
		proxyListenAddr.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		proxyListenAddr.sin_port = tcpListen.load();
		CHECK(proxyListenAddr.sin_port != 0);
		CHECK(connect(localClient, reinterpret_cast<PSOCKADDR>(&proxyListenAddr), sizeof(proxyListenAddr)) == 0);

		const int totalBytes = 256 * 1024;
		vector<char> sent(totalBytes);
		for (int i = 0; i < totalBytes; ++i)
			sent[i] = static_cast<char>((i * 31 + 7) & 0xff);

		CHECK(SendAllSock(localClient, sent.data(), totalBytes));
		CHECK(shutdown(localClient, SD_SEND) == 0); // Half-close: echo response must still arrive!

		vector<char> recvd;
		char buf[8192];
		for (;;)
		{
			const int n = recv(localClient, buf, sizeof(buf), 0);
			if (n <= 0)
				break;
			recvd.insert(recvd.end(), buf, buf + n);
		}
		closesocket(localClient);

		CHECK(recvd == sent);
		CHECK(aio_getUP() == static_cast<ULONG64>(totalBytes));
		CHECK(aio_getDL() == static_cast<ULONG64>(totalBytes));

		TCPHandler::FREE();
		IocpPool::Shutdown();

		closesocket(echoListener);
		echoThread.join();
		socks.Stop();
		aio_dial(AIO_TGTUSER, const_cast<LPWSTR>(L""));
		aio_dial(AIO_TGTPASS, const_cast<LPWSTR>(L""));

		puts("[PASS] TestTcpRelayAuthPayloadHalfCloseAndCleanFree");
	}

	void TestParentProcessRuleResolution()
	{
		ResetMocks();
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_BYPNAME, const_cast<LPWSTR>(L"launcher\\.exe$")) == TRUE);
		ProcessInfo child{ L"C:\\Games\\worker.exe", 20, 200, true };
		ProcessInfo parent{ L"C:\\Games\\launcher.exe", 0, 100, true };
		int lookups = 0;
		auto loadParent = [&](DWORD pid)
		{
			CHECK(pid == 20);
			++lookups;
			return parent;
		};
		// An unknown child cannot inherit a bypass before its own rule is known.
		auto unknown = child;
		unknown.name = L"Unknown";
		auto decision = ClassifyProcessRules(unknown, true, loadParent);
		CHECK(decision.lookupPending && decision.ruleSource == "Process.Unknown");
		CHECK(!decision.bypass && !decision.handle && lookups == 0);
		// A known direct child rule keeps precedence over its parent's bypass.
		auto game = child;
		game.name = L"C:\\Games\\game.exe";
		decision = ClassifyProcessRules(game, true, loadParent);
		CHECK(decision.handle && !decision.bypass && !decision.lookupPending && lookups == 0);
		CHECK(decision.ruleSource == "Process.Handle");
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(decision.bypass && !decision.handle && !decision.lookupPending);
		CHECK(decision.ruleSource == "Parent.Bypass");
		// A matched parent with incomplete timestamps must not resolve to a bypass.
		parent.createTime = 0;
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(decision.lookupPending && decision.ruleSource == "Process.Unknown");
		CHECK(!decision.bypass && !decision.handle);
		parent.createTime = 100;
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(decision.bypass && !decision.lookupPending);
		// An unresolved intermediate link cannot turn the remaining chain into a non-match.
		parent.name = L"C:\\Games\\helper.exe";
		parent.parentId = 30;
		parent.createTime = 0;
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(decision.lookupPending && decision.ruleSource == "Process.Unknown");
		parent.parentId = 0;
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(!decision.lookupPending && decision.ruleSource == "Process.Unmatched");
		parent.createTime = 100;
		// A live but unreadable parent is unresolved, not a stable non-match.
		parent.name = L"Unknown";
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(decision.lookupPending && decision.ruleSource == "Process.Unknown");
		parent.name = L"C:\\Games\\game.exe";
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(decision.handle && !decision.lookupPending && decision.ruleSource == "Parent.Handle");
		// Exited and recycled parents cannot supply inherited rules.
		parent.exited = true;
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(!decision.handle && !decision.bypass && !decision.lookupPending && decision.ruleSource == "Process.Unmatched");
		parent.exited = false;
		parent.createTime = 300;
		decision = ClassifyProcessRules(child, true, loadParent);
		CHECK(!decision.handle && !decision.lookupPending && decision.ruleSource == "Process.Unmatched");
		// An unavailable parent-id lookup must also be retried.
		auto missingLineage = child;
		missingLineage.parentLoaded = false;
		decision = ClassifyProcessRules(missingLineage, true, loadParent);
		CHECK(decision.lookupPending && decision.ruleSource == "Process.Unknown");

		// Verify the inherited bypass flag is honored on the actual UDP DNS path.
		CHECK(aio_dial(AIO_FILTERPARENT, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_DNSONLY, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_DNSPROX, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_init() == TRUE);
		wchar_t imagePath[1024]{};
		CHECK(GetModuleFileNameW(nullptr, imagePath, static_cast<DWORD>(std::size(imagePath))) != 0);
		STARTUPINFOW startup{};
		startup.cb = sizeof(startup);
		PROCESS_INFORMATION process{};
		CHECK(CreateProcessW(imagePath, nullptr, nullptr, nullptr, FALSE, CREATE_SUSPENDED | CREATE_NO_WINDOW,
			nullptr, nullptr, &startup, &process));
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessNames[process.dwProcessId] = child.name;
			g_mockProcessNames[GetCurrentProcessId()] = L"C:\\Games\\launcher.exe";
		}
		NF_UDP_CONN_INFO udpInfo{};
		udpInfo.processId = process.dwProcessId;
		udpInfo.ip_family = AF_INET;
		udpCreated(181, &udpInfo);
		SOCKADDR_IN6 dnsTarget{};
		auto* v4 = reinterpret_cast<sockaddr_in*>(&dnsTarget);
		v4->sin_family = AF_INET;
		v4->sin_port = htons(53);
		v4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		const char dnsPacket[12]{};
		udpSend(181, reinterpret_cast<const unsigned char*>(&dnsTarget), dnsPacket, sizeof(dnsPacket), nullptr);
		udpClosed(181, &udpInfo);
		TerminateProcess(process.hProcess, 0);
		CloseHandle(process.hThread);
		CloseHandle(process.hProcess);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_directUdpSends == 1);
		}
		// DNS-only configurations may still depend on a parent/process bypass rule.
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_BYPNAME, const_cast<LPWSTR>(L"launcher\\.exe$")) == TRUE);
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessName = L"Unknown";
		}
		udpInfo.processId = 0xFFFFFFF0;
		udpCreated(182, &udpInfo);
		const auto previousUpload = aio_getUP();
		udpSend(182, reinterpret_cast<const unsigned char*>(&dnsTarget), dnsPacket, sizeof(dnsPacket), nullptr);
		CHECK(aio_getUP() == previousUpload); // No DNS proxy while the bypass decision is pending.
		v4->sin_port = htons(12345);
		udpSend(182, reinterpret_cast<const unsigned char*>(&dnsTarget), dnsPacket, sizeof(dnsPacket), nullptr);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_directUdpSends == 2); // Ordinary UDP stays direct when there are no handle rules.
		}
		udpClosed(182, &udpInfo);
		aio_free();
		CHECK(aio_dial(AIO_FILTERPARENT, const_cast<LPWSTR>(L"false")) == TRUE);
		puts("[PASS] TestParentProcessRuleResolution");
	}

	void TestUdpRelayNonBlockingSendOptionsAndContextLimit()
	{
		ResetMocks();

		SOCKET echoUdp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
		CHECK(echoUdp != INVALID_SOCKET);
		SOCKADDR_IN echoBind{};
		echoBind.sin_family = AF_INET;
		echoBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(echoUdp, reinterpret_cast<PSOCKADDR>(&echoBind), sizeof(echoBind)) == 0);
		const USHORT echoPort = GetBoundPort(echoUdp);
		atomic<bool> stopEcho{ false };
		thread echoThread([&]()
		{
			char buf[2048];
			SOCKADDR_IN from{};
			int fromLen = sizeof(from);
			while (!stopEcho.load())
			{
				const int n = recvfrom(echoUdp, buf, sizeof(buf), 0, reinterpret_cast<PSOCKADDR>(&from), &fromLen);
				if (n <= 0)
					break;
				sendto(echoUdp, buf, n, 0, reinterpret_cast<PSOCKADDR>(&from), fromLen);
			}
		});

		MockSocks5Server socks("", "");
		const wstring portStr = to_wstring(socks.Port());

		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERICMP, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_DNSHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(L"5353")) == TRUE);
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(portStr.c_str())) == TRUE);

		CHECK(aio_init() == TRUE);

		NF_UDP_CONN_INFO info{};
		info.processId = GetCurrentProcessId() + 99999; // non-self PID mapped to mock L"game.exe"
		info.ip_family = AF_INET;
		udpCreated(101, &info);

		// Build NF_UDP_OPTIONS with exact 12-byte options tail.
		vector<char> optBuf(offsetof(NF_UDP_OPTIONS, options) + 12);
		auto* opts = reinterpret_cast<PNF_UDP_OPTIONS>(optBuf.data());
		opts->flags = 0x20;
		opts->optionsLength = 12;
		for (int i = 0; i < 12; ++i)
			opts->options[i] = static_cast<unsigned char>(0xA1 + i);

		SOCKADDR_IN6 target{};
		auto* t4 = reinterpret_cast<SOCKADDR_IN*>(&target);
		t4->sin_family = AF_INET;
		t4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		t4->sin_port = htons(echoPort);

		const char msg[] = "hello-udp-iocp";
		const auto* targetBytes = reinterpret_cast<const unsigned char*>(&target);
		const int msgLen = static_cast<int>(sizeof(msg) - 1);

		// Direct inbound datagrams follow the same process, IP and DNS rules as sends.
		CHECK(!eh_closeUdpFlow(101, 0));
		udpReceive(101, targetBytes, msg, msgLen, opts);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_udpReceives.empty());
		}
		CHECK(aio_dial(AIO_BYPIP, const_cast<LPWSTR>(L"127.0.0.1/32")) == TRUE);
		udpReceive(101, targetBytes, msg, msgLen, opts);
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"false")) == TRUE);
		udpReceive(101, targetBytes, msg, msgLen, opts);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		SOCKADDR_IN6 dnsTarget = target;
		reinterpret_cast<SOCKADDR_IN*>(&dnsTarget)->sin_port = htons(53);
		const auto* dnsBytes = reinterpret_cast<const unsigned char*>(&dnsTarget);
		udpReceive(101, dnsBytes, msg, msgLen, opts);
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"true")) == TRUE);
		udpReceive(101, dnsBytes, msg, msgLen, opts);
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"false")) == TRUE);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_udpReceives.size() == 3);
			g_udpReceives.clear();
		}
		// If both NetFilter lookups fail, a real process image is resolved through Windows.
		wchar_t imagePath[1024]{};
		CHECK(GetModuleFileNameW(nullptr, imagePath, static_cast<DWORD>(std::size(imagePath))) != 0);
		STARTUPINFOW startup{};
		startup.cb = sizeof(startup);
		PROCESS_INFORMATION child{};
		CHECK(CreateProcessW(imagePath, nullptr, nullptr, nullptr, FALSE, CREATE_SUSPENDED | CREATE_NO_WINDOW,
			nullptr, nullptr, &startup, &child));
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessName.clear();
		}
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L".+")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);
		NF_TCP_CONN_INFO fallbackTcp{};
		fallbackTcp.processId = child.dwProcessId;
		fallbackTcp.ip_family = AF_INET;
		fallbackTcp.filteringFlag = NF_INDICATE_CONNECT_REQUESTS;
		memcpy(fallbackTcp.remoteAddress, &target, sizeof(SOCKADDR_IN));
		tcpConnectRequest(106, &fallbackTcp);
		const bool redirected = fallbackTcp.filteringFlag != NF_BLOCK &&
			reinterpret_cast<sockaddr_in*>(fallbackTcp.remoteAddress)->sin_port == tcpListen.load();
		tcpClosed(106, &fallbackTcp);
		TerminateProcess(child.hProcess, 0);
		CloseHandle(child.hThread);
		CloseHandle(child.hProcess);
		CHECK(redirected);
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"false")) == TRUE);

		// A temporarily unknown process must not be treated as an unmatched direct route.
		NF_UDP_CONN_INFO unknownInfo = info;
		unknownInfo.processId = 0xFFFFFFF0;
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessName = L"Unknown";
		}
		udpCreated(104, &unknownInfo);
		udpSend(104, targetBytes, msg, msgLen, opts);
		udpReceive(104, targetBytes, msg, msgLen, opts);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);
		NF_TCP_CONN_INFO unknownTcp{};
		unknownTcp.processId = unknownInfo.processId;
		unknownTcp.ip_family = AF_INET;
		unknownTcp.filteringFlag = NF_INDICATE_CONNECT_REQUESTS;
		memcpy(unknownTcp.remoteAddress, &target, sizeof(SOCKADDR_IN));
		tcpConnectRequest(105, &unknownTcp);
		CHECK(unknownTcp.filteringFlag == NF_BLOCK);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"false")) == TRUE);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_directUdpSends == 0);
			CHECK(g_udpReceives.empty());
			CHECK(find(g_disabledTcpEndpoints.begin(), g_disabledTcpEndpoints.end(), 105) == g_disabledTcpEndpoints.end());
		}
		// Explicit IP bypass remains valid even if the process image is unavailable.
		CHECK(aio_dial(AIO_BYPIP, const_cast<LPWSTR>(L"127.0.0.1/32")) == TRUE);
		udpSend(104, targetBytes, msg, msgLen, opts);
		udpReceive(104, targetBytes, msg, msgLen, opts);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_directUdpSends == 1 && g_udpReceives.size() == 1);
			g_directUdpSends = 0;
			g_udpReceives.clear();
			g_mockProcessName = L"C:\\Games\\game.exe";
		}
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		// The original UDP endpoint recovers without a rules reload or socket recreation.
		this_thread::sleep_for(chrono::milliseconds(260));
		udpSend(104, targetBytes, msg, msgLen, opts);
		{
			unique_lock<mutex> ul(g_mockLock);
			CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); }));
			CHECK(g_udpReceives[0].id == 104);
			CHECK(g_directUdpSends == 0);
			g_udpReceives.clear();
		}
		udpClosed(104, &unknownInfo);
		CHECK(!eh_closeUdpFlow(101, 0));
		const auto t0 = chrono::steady_clock::now();
		udpSend(101, reinterpret_cast<const unsigned char*>(&target), msg, static_cast<int>(sizeof(msg) - 1), opts);
		const auto elapsedMs = chrono::duration_cast<chrono::milliseconds>(chrono::steady_clock::now() - t0).count();
		CHECK(elapsedMs < 100); // must never block callback thread on SOCKS handshake

		{
			unique_lock<mutex> ul(g_mockLock);
			const bool got = g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); });
			CHECK(got);
			CHECK(g_udpReceives[0].id == 101);
			CHECK(string(g_udpReceives[0].payload.begin(), g_udpReceives[0].payload.end()) == "hello-udp-iocp");
			CHECK(g_udpReceives[0].options == optBuf);
		}

		// Missing creation metadata is recovered from the driver; unknown endpoints stay filtered.
		udpCreated(103, nullptr);
		udpReceive(103, targetBytes, msg, msgLen, opts);
		udpSend(103, reinterpret_cast<const unsigned char*>(&target), msg, static_cast<int>(sizeof(msg) - 1), opts);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_disabledUdpEndpoints.empty());
			CHECK(g_directUdpSends == 0);
			CHECK(g_udpReceives.size() == 1);
			g_udpReceives.clear();
			g_mockUdpInfo.emplace(103, info);
		}
		udpReceive(103, targetBytes, msg, msgLen, opts);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_udpReceives.empty());
		}
		udpSend(103, targetBytes, msg, msgLen, opts);
		{
			unique_lock<mutex> ul(g_mockLock);
			CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); }));
			CHECK(g_udpReceives[0].id == 103);
			CHECK(g_directUdpSends == 0);
		}
		udpClosed(103, &info);

		// A live endpoint must follow hot process rule changes in both directions.
		CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_BYPNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")) == TRUE);
		udpSend(101, reinterpret_cast<const unsigned char*>(&target), msg, static_cast<int>(sizeof(msg) - 1), opts);
		udpCreated(102, &info);
		udpSend(102, reinterpret_cast<const unsigned char*>(&target), msg, static_cast<int>(sizeof(msg) - 1), opts);
		udpReceive(101, targetBytes, msg, msgLen, opts);
		udpReceive(102, targetBytes, msg, msgLen, opts);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_directUdpSends == 2);
			CHECK(g_udpReceives.size() == 3);
			g_directUdpSends = 0;
			g_udpReceives.clear();
		}
		CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")) == TRUE);
		udpReceive(102, targetBytes, msg, msgLen, opts);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_udpReceives.empty());
		}
		udpSend(102, targetBytes, msg, msgLen, opts);
		{
			unique_lock<mutex> ul(g_mockLock);
			CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); }));
			CHECK(g_udpReceives[0].id == 102);
			CHECK(g_directUdpSends == 0);
		}

		// Keep both the process and the UDP endpoint unchanged while switching
		// upstreams. Each new association must use the route's own source address.
		{
			MockSocks5Server other("", "");
			for (auto* server : { &other, &socks })
			{
				const wstring mapping = L"9 0 " + to_wstring(server->Port());
				CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")));
				CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")));
				CHECK(aio_dial(AIO_ROUTE, const_cast<LPWSTR>(mapping.c_str())));
				CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")));
				CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")));
				{
					lock_guard<mutex> lg(g_mockLock);
					g_udpReceives.clear();
				}
				udpSend(102, targetBytes, msg, msgLen, opts);
				unique_lock<mutex> ul(g_mockLock);
				CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); }));
				CHECK(g_udpReceives[0].id == 102 && g_directUdpSends == 0);
				CHECK(server->lastUdpSource == (0x7F010000u | server->Port()));
				const auto associations = server->udpAssociations.load();
				g_udpReceives.clear();
				ul.unlock();
				CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")));
				CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"verify\\.exe$")));
				CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")));
				CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")));
				udpSend(102, targetBytes, msg, msgLen, opts);
				ul.lock();
				CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); }));
				CHECK(server->udpAssociations.load() == associations);
			}
			CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")));
			CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")));
			CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")));
			CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")));
			puts("[PASS] Routed UDP endpoint reassociation");
		}

		// Idle sockets must not consume any of the 1024 relay contexts.
		for (ENDPOINT_ID eid = 1000; eid < 1000 + 1030; ++eid)
		{
			udpCreated(eid, &info);
			CHECK(!eh_closeUdpFlow(eid, 0));
		}
		{
			lock_guard<mutex> lg(g_mockLock);
			g_udpReceives.clear();
		}
		udpSend(2029, targetBytes, msg, msgLen, opts);
		{
			unique_lock<mutex> ul(g_mockLock);
			CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); }));
			CHECK(g_udpReceives[0].id == 2029);
		}
		udpClosed(2029, &info);
		udpCreated(2029, &info);

		// Only sockets with actual proxy sends consume slots; overflow stays filtered.
		for (ENDPOINT_ID eid = 1000; eid < 2023; ++eid)
			udpSend(eid, targetBytes, msg, msgLen, opts);
		udpSend(2029, targetBytes, msg, msgLen, opts);
		CHECK(!eh_closeUdpFlow(2029, 0));
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_disabledUdpEndpoints.empty());
			CHECK(g_directUdpSends == 0);
			g_udpReceives.clear();
		}
		vector<char> events(65536);
		CHECK(aio_drainConnectionEventsJson(0, events.data(), static_cast<int>(events.size())) > 0);
		CHECK(strstr(events.data(), "UDP relay context limit reached") != nullptr);

		// A previously capacity-limited endpoint can resume proxying when a slot is freed.
		udpClosed(102, &info);
		udpSend(2029, targetBytes, msg, msgLen, opts);
		CHECK(eh_closeUdpFlow(2029, 0));
		// Closing all relays releases slots even while the application's sockets remain open.
		aio_closeAllConnections();
		CHECK(!eh_closeUdpFlow(1000, 0));
		udpSend(2029, targetBytes, msg, msgLen, opts);
		CHECK(eh_closeUdpFlow(2029, 0));
		udpClosed(2029, &info);
		udpClosed(101, &info);
		aio_free();
		CHECK(aio_getUP() == 0);
		CHECK(aio_getDL() == 0);

		stopEcho = true;
		closesocket(echoUdp);
		echoThread.join();
		socks.Stop();
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);

		puts("[PASS] TestUdpRelayNonBlockingSendOptionsAndContextLimit");
	}

	void TestIcmpSchedulerOrderingAndCancellation()
	{
		InitError initError{};
		ResetMocks();
		CHECK(IPEventHandler::INIT(initError));

		auto makeEchoPacket = [](BYTE seqByte)
		{
			vector<char> pkt(28, 0);
			pkt[0] = 0x45;
			pkt[3] = 28;
			pkt[8] = 64;
			pkt[9] = IPPROTO_ICMP;
			pkt[12] = 10; pkt[13] = 0; pkt[14] = 0; pkt[15] = 2;
			pkt[16] = 1; pkt[17] = 1; pkt[18] = 1; pkt[19] = 1;
			pkt[20] = 0x08; // Echo request
			pkt[27] = seqByte;
			return pkt;
		};

		NF_IP_PACKET_OPTIONS opts{};
		opts.ip_family = AF_INET;
		opts.ipHeaderSize = 20;

		const auto pktSlow = makeEchoPacket(1);
		const auto pktFast = makeEchoPacket(2);

		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"120")) == TRUE);
		ipSend(pktSlow.data(), static_cast<int>(pktSlow.size()), &opts);

		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"15")) == TRUE);
		ipSend(pktFast.data(), static_cast<int>(pktFast.size()), &opts);

		{
			unique_lock<mutex> ul(g_mockLock);
			const bool gotBoth = g_mockCv.wait_for(ul, chrono::seconds(3), []() { return g_ipReceives.size() >= 2; });
			CHECK(gotBoth);
			CHECK(g_ipReceives[0].packet[20] == 0x00); // Echo reply
			CHECK(static_cast<BYTE>(g_ipReceives[0].packet[27]) == 2); // 15ms packet delivered first
			CHECK(static_cast<BYTE>(g_ipReceives[1].packet[27]) == 1); // 120ms packet delivered second
			// Swapped IPs: reply dst == original src (10.0.0.2)
			CHECK(g_ipReceives[0].packet[16] == 10 && g_ipReceives[0].packet[19] == 2);
		}

		// Queue a 5000ms delayed packet and verify FREE() cancels immediately.
		const auto pktLong = makeEchoPacket(9);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"5000")) == TRUE);
		ipSend(pktLong.data(), static_cast<int>(pktLong.size()), &opts);

		const auto freeStart = chrono::steady_clock::now();
		IPEventHandler::FREE();
		const auto freeMs = chrono::duration_cast<chrono::milliseconds>(chrono::steady_clock::now() - freeStart).count();
		CHECK(freeMs < 500);
		CHECK(aio_dial(AIO_ICMPING, const_cast<LPWSTR>(L"0")) == TRUE);

		puts("[PASS] TestIcmpSchedulerOrderingAndCancellation");
	}

	vector<char> BuildDnsPacket(USHORT txId)
	{
		vector<char> pkt(16, 0);
		memcpy(pkt.data(), &txId, 2);
		pkt[2] = 0x01;
		pkt[5] = 0x01; // QDCOUNT = 1
		return pkt;
	}

	void TestDnsDirectAndProxiedMultiplexing()
	{
		InitError initError{};
		ResetMocks();

		SOCKET mockDns = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
		CHECK(mockDns != INVALID_SOCKET);
		SOCKADDR_IN dnsBind{};
		dnsBind.sin_family = AF_INET;
		dnsBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(mockDns, reinterpret_cast<PSOCKADDR>(&dnsBind), sizeof(dnsBind)) == 0);
		const USHORT mockDnsPort = GetBoundPort(mockDns);

		SOCKET spoofSock = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
		CHECK(spoofSock != INVALID_SOCKET);
		SOCKADDR_IN spoofBind{};
		spoofBind.sin_family = AF_INET;
		spoofBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(spoofSock, reinterpret_cast<PSOCKADDR>(&spoofBind), sizeof(spoofBind)) == 0);

		atomic<bool> stopDns{ false };
		USHORT observedWireId = 0;
		SOCKADDR_IN lastQueryClient{};
		atomic<bool> holdReply{ true };
		thread dnsThread([&]()
		{
			char buf[512];
			int fromLen = sizeof(lastQueryClient);
			while (!stopDns.load())
			{
				const int n = recvfrom(mockDns, buf, sizeof(buf), 0, reinterpret_cast<PSOCKADDR>(&lastQueryClient), &fromLen);
				if (n < 12)
				{
					if (n <= 0) break;
					continue;
				}
				memcpy(&observedWireId, buf, 2);

				// First while holdReply is true: send a wrong wireId from real peer AND a spoofed response from rogue socket.
				if (holdReply.load())
				{
					char wrongId[16];
					memcpy(wrongId, buf, 16);
					const USHORT badTx = static_cast<USHORT>(observedWireId ^ 0x5555);
					memcpy(wrongId, &badTx, 2);
					wrongId[2] = static_cast<char>(0x81);
					sendto(mockDns, wrongId, 16, 0, reinterpret_cast<PSOCKADDR>(&lastQueryClient), fromLen);

					char spoofPkt[16];
					memcpy(spoofPkt, buf, 16);
					spoofPkt[2] = static_cast<char>(0x81);
					sendto(spoofSock, spoofPkt, 16, 0, reinterpret_cast<PSOCKADDR>(&lastQueryClient), fromLen);
					this_thread::sleep_for(chrono::milliseconds(40));
				}

				buf[2] = static_cast<char>(0x81);
				sendto(mockDns, buf, n, 0, reinterpret_cast<PSOCKADDR>(&lastQueryClient), fromLen);
			}
		});

		const wstring dnsPortStr = to_wstring(mockDnsPort);
		CHECK(aio_dial(AIO_DNSHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(dnsPortStr.c_str())) == TRUE);

		vector<char> optBuf(offsetof(NF_UDP_OPTIONS, options) + 6, 0);
		auto* opts = reinterpret_cast<PNF_UDP_OPTIONS>(optBuf.data());
		opts->flags = 0x20;
		opts->optionsLength = 6;
		opts->options[0] = 0x42;

		SOCKADDR_IN6 target{};
		auto* t4 = reinterpret_cast<SOCKADDR_IN*>(&target);
		t4->sin_family = AF_INET;
		t4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		t4->sin_port = htons(53);

		// 1. Direct persistent DNS socket test
		CHECK(aio_dial(AIO_DNSPROX, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(DNSHandler::INIT(initError));
		const USHORT origIdDirect = 0x1234;
		const auto pktDirect = BuildDnsPacket(origIdDirect);
		DNSHandler::CreateHandler(77, &target, pktDirect.data(), static_cast<int>(pktDirect.size()), opts);

		{
			unique_lock<mutex> ul(g_mockLock);
			const bool got = g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); });
			CHECK(got);
			CHECK(g_udpReceives.size() == 1); // spoofed peer and wrong wireId must both be dropped
			CHECK(g_udpReceives[0].id == 77);
			USHORT gotTxId = 0;
			memcpy(&gotTxId, g_udpReceives[0].payload.data(), 2);
			CHECK(gotTxId == origIdDirect);
			CHECK(g_udpReceives[0].options == optBuf);
		}
		DNSHandler::FREE();

		// 2. Proxied SOCKS5 DNS multiplexing test
		ResetMocks();
		holdReply = false;
		MockSocks5Server socks("", "");
		const wstring socksPortStr = to_wstring(socks.Port());
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(socksPortStr.c_str())) == TRUE);
		CHECK(aio_dial(AIO_DNSPROX, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(DNSHandler::INIT(initError));

		const USHORT origIdProx = 0xABCD;
		const auto pktProx = BuildDnsPacket(origIdProx);
		DNSHandler::CreateHandler(88, &target, pktProx.data(), static_cast<int>(pktProx.size()), opts);

		{
			unique_lock<mutex> ul(g_mockLock);
			const bool got = g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); });
			CHECK(got);
			CHECK(g_udpReceives[0].id == 88);
			USHORT gotTxId = 0;
			memcpy(&gotTxId, g_udpReceives[0].payload.data(), 2);
			CHECK(gotTxId == origIdProx);
			CHECK(g_udpReceives[0].options == optBuf);
		}
		DNSHandler::FREE();

		stopDns = true;
		closesocket(mockDns);
		closesocket(spoofSock);
		dnsThread.join();
		socks.Stop();

		puts("[PASS] TestDnsDirectAndProxiedMultiplexing");
	}

	void TestLifecycleDnsRefCountBypassLoopAndSpoofProtection()
	{
		InitError initError{};
		ResetMocks();

		// 1. Validate strict port bounds rejection in aio_dial
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(L"0")) == FALSE);
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(L"65536")) == FALSE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(L"0")) == FALSE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(L"abc")) == FALSE);
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(L"5353")) == TRUE);

		// 2. Repeated DNSHandler::INIT while TCPHandler is active must NOT tear down IocpPool
		USHORT echoTcpPort = 0;
		SOCKET tcpEchoListener = CreateLoopbackTcpListener(echoTcpPort);
		thread tcpEchoThread([tcpEchoListener]()
		{
			SOCKET c = accept(tcpEchoListener, NULL, NULL);
			if (c == INVALID_SOCKET)
				return;
			char buf[64];
			const int n = recv(c, buf, sizeof(buf), 0);
			if (n > 0)
				SendAllSock(c, buf, n);
			shutdown(c, SD_SEND);
			closesocket(c);
		});

		MockSocks5Server socks("", "");
		const wstring portStr = to_wstring(socks.Port());
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(portStr.c_str())) == TRUE);
		CHECK(aio_dial(AIO_DNSHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);

		CHECK(IocpPool::Init(initError));
		CHECK(TCPHandler::INIT(initError));

		SOCKET localClient = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
		CHECK(localClient != INVALID_SOCKET);
		SOCKADDR_IN localBind{};
		localBind.sin_family = AF_INET;
		localBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(localClient, reinterpret_cast<PSOCKADDR>(&localBind), sizeof(localBind)) == 0);

		SOCKADDR_IN6 clientCtx{};
		int clientCtxLen = sizeof(SOCKADDR_IN);
		CHECK(getsockname(localClient, reinterpret_cast<PSOCKADDR>(&clientCtx), &clientCtxLen) == 0);
		SOCKADDR_IN6 targetCtx{};
		auto* target4 = reinterpret_cast<SOCKADDR_IN*>(&targetCtx);
		target4->sin_family = AF_INET;
		target4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		target4->sin_port = htons(echoTcpPort);
		TCPHandler::CreateHandler(42, clientCtx, targetCtx);

		SOCKADDR_IN proxyListenAddr{};
		proxyListenAddr.sin_family = AF_INET;
		proxyListenAddr.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		proxyListenAddr.sin_port = tcpListen.load();
		CHECK(proxyListenAddr.sin_port != 0);
		CHECK(connect(localClient, reinterpret_cast<PSOCKADDR>(&proxyListenAddr), sizeof(proxyListenAddr)) == 0);

		// Calling DNSHandler::INIT twice must leave TCP IOCP pumping intact.
		CHECK(DNSHandler::INIT(initError));
		CHECK(DNSHandler::INIT(initError));
		DNSHandler::FREE();

		const char ping[] = "ping-after-dns-reinit";
		CHECK(SendAllSock(localClient, ping, static_cast<int>(sizeof(ping) - 1)));
		char pong[64]{};
		CHECK(RecvExactSock(localClient, pong, static_cast<int>(sizeof(ping) - 1)));
		CHECK(string(pong, sizeof(ping) - 1) == ping);

		closesocket(localClient);
		TCPHandler::FREE();
		IocpPool::Shutdown();
		closesocket(tcpEchoListener);
		tcpEchoThread.join();
		socks.Stop();

		// 3. Bypassed process remains filtered for rule updates, but its datagrams stay direct.
		ResetMocks();
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessName = L"C:\\Program Files\\Netch\\bin\\mihomo.exe";
		}
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_BYPNAME, const_cast<LPWSTR>(L"mihomo\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_DNSONLY, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERICMP, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_init() == TRUE);

		NF_UDP_CONN_INFO udpInfo{};
		udpInfo.processId = GetCurrentProcessId() + 88888;
		udpInfo.ip_family = AF_INET;
		udpCreated(501, &udpInfo);
		SOCKADDR_IN6 bypassTarget{};
		auto* bypass4 = reinterpret_cast<SOCKADDR_IN*>(&bypassTarget);
		bypass4->sin_family = AF_INET;
		bypass4->sin_port = htons(443);
		bypass4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		const char bypassPayload[] = "bypass";
		udpSend(501, reinterpret_cast<const unsigned char*>(&bypassTarget), bypassPayload, sizeof(bypassPayload), nullptr);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_disabledUdpEndpoints.empty());
			CHECK(g_directUdpSends == 1);
		}
		aio_free();

		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_init() == TRUE);
		udpCreated(502, &udpInfo);
		udpSend(502, reinterpret_cast<const unsigned char*>(&bypassTarget), bypassPayload, sizeof(bypassPayload), nullptr);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_disabledUdpEndpoints.empty());
			CHECK(g_directUdpSends == 2);
		}
		aio_free();
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);

		// 4. Dual-stack [::]:port wildcard UDP ASSOCIATE over IPv4 control peer + spoofed sender filtering
		ResetMocks();
		CHECK(IocpPool::Init(initError));

		USHORT v6SocksPort = 0;
		SOCKET v6TcpListener = CreateLoopbackTcpListener(v6SocksPort);
		SOCKET relayUdp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
		CHECK(relayUdp != INVALID_SOCKET);
		SOCKADDR_IN relayBind{};
		relayBind.sin_family = AF_INET;
		relayBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(relayUdp, reinterpret_cast<PSOCKADDR>(&relayBind), sizeof(relayBind)) == 0);
		const USHORT relayPortHost = GetBoundPort(relayUdp);
		const USHORT relayPortNet = htons(relayPortHost);

		atomic<bool> stopCustomSocks{ false };
		thread customSocksCtrl([&]()
		{
			SOCKET c = accept(v6TcpListener, NULL, NULL);
			if (c == INVALID_SOCKET)
				return;
			char hello[3]{};
			if (RecvExactSock(c, hello, 3))
			{
				const char choice[2] = { 0x05, 0x00 };
				SendAllSock(c, choice, 2);
				char req[10]{};
				if (RecvExactSock(c, req, 10) && req[1] == 0x03)
				{
					// Reply with ATYP=0x04 wildcard IPv6 [::]:relayPortNet
					char reply[22]{};
					reply[0] = 0x05;
					reply[3] = 0x04;
					memcpy(reply + 20, &relayPortNet, 2);
					SendAllSock(c, reply, sizeof(reply));
					while (!stopCustomSocks.load())
					{
						char tmp[8];
						if (recv(c, tmp, sizeof(tmp), 0) <= 0)
							break;
					}
				}
			}
			closesocket(c);
		});

		const wstring v6PortW = to_wstring(v6SocksPort);
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(v6PortW.c_str())) == TRUE);

		auto udp = make_shared<SocksHelper::UDP>();
		CHECK(udp->Associate());
		CHECK(udp->address.sin6_family == AF_INET6);
		CHECK(IN6_IS_ADDR_V4MAPPED(&udp->address.sin6_addr));
		CHECK(udp->CreateUDP());

		SOCKADDR_IN6 localUdpBound{};
		int localUdpLen = sizeof(localUdpBound);
		CHECK(getsockname(udp->udpSocket.load(), reinterpret_cast<PSOCKADDR>(&localUdpBound), &localUdpLen) == 0);
		const USHORT localUdpPort = localUdpBound.sin6_port;

		mutex cbLock;
		condition_variable cbCv;
		vector<string> receivedPayloads;
		CHECK(udp->StartAsync([&](const SOCKADDR_IN6&, const char* data, int len)
		{
			lock_guard<mutex> lg(cbLock);
			receivedPayloads.emplace_back(data, len);
			cbCv.notify_all();
		}));

		// Send spoofed SOCKS5 UDP packet from rogue loopback port -> must be dropped
		SOCKET rogueUdp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
		CHECK(rogueUdp != INVALID_SOCKET);
		char spoofFrame[16]{};
		spoofFrame[3] = 0x01;
		spoofFrame[4] = 1; spoofFrame[5] = 1; spoofFrame[6] = 1; spoofFrame[7] = 1;
		spoofFrame[8] = 0; spoofFrame[9] = 53;
		memcpy(spoofFrame + 10, "spoof!", 6);
		SOCKADDR_IN rogueDest{};
		rogueDest.sin_family = AF_INET;
		rogueDest.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		rogueDest.sin_port = localUdpPort;
		sendto(rogueUdp, spoofFrame, sizeof(spoofFrame), 0, reinterpret_cast<PSOCKADDR>(&rogueDest), sizeof(rogueDest));
		closesocket(rogueUdp);

		// Send real packet through ::ffff:127.0.0.1 relay on AF_INET6 socket (requires IPV6_V6ONLY=0)
		SOCKADDR_IN6 fakeDest{};
		auto* fakeDest4 = reinterpret_cast<SOCKADDR_IN*>(&fakeDest);
		fakeDest4->sin_family = AF_INET;
		fakeDest4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		fakeDest4->sin_port = htons(9999);
		const char realMsg[] = "v4mapped-ok";
		CHECK(udp->Send(&fakeDest, realMsg, static_cast<int>(sizeof(realMsg) - 1)) == static_cast<int>(sizeof(realMsg) - 1));

		char relayBuf[128]{};
		SOCKADDR_IN clientFrom{};
		int clientFromLen = sizeof(clientFrom);
		const int rn = recvfrom(relayUdp, relayBuf, sizeof(relayBuf), 0, reinterpret_cast<PSOCKADDR>(&clientFrom), &clientFromLen);
		CHECK(rn == 10 + static_cast<int>(sizeof(realMsg) - 1));
		sendto(relayUdp, relayBuf, rn, 0, reinterpret_cast<PSOCKADDR>(&clientFrom), clientFromLen);

		{
			unique_lock<mutex> ul(cbLock);
			const bool got = cbCv.wait_for(ul, chrono::seconds(5), [&]() { return !receivedPayloads.empty(); });
			CHECK(got);
			CHECK(receivedPayloads.size() == 1);
			CHECK(receivedPayloads[0] == "v4mapped-ok");
		}

		udp->Stop();
		stopCustomSocks = true;
		closesocket(v6TcpListener);
		closesocket(relayUdp);
		customSocksCtrl.join();
		SocksHelper::UDP::WaitAllIoDrained();
		IocpPool::Shutdown();

		puts("[PASS] TestLifecycleDnsRefCountBypassLoopAndSpoofProtection");
	}

	string QueryConnectionsJson()
	{
		int cap = aio_getConnectionsJson(nullptr, 0) + 1;
		for (;;)
		{
			vector<char> buf(static_cast<size_t>(cap), '\0');
			const int needed = aio_getConnectionsJson(buf.data(), cap);
			CHECK(needed >= 0);
			if (needed < cap)
				return string(buf.data(), static_cast<size_t>(needed));
			cap = needed + 4096;
		}
	}

	string DrainEventsJson(ULONG64 afterSeq)
	{
		int cap = aio_drainConnectionEventsJson(afterSeq, nullptr, 0) + 1;
		for (;;)
		{
			vector<char> buf(static_cast<size_t>(cap), '\0');
			const int needed = aio_drainConnectionEventsJson(afterSeq, buf.data(), cap);
			CHECK(needed >= 0);
			if (needed < cap)
				return string(buf.data(), static_cast<size_t>(needed));
			cap = needed + 4096;
		}
	}

	ULONG64 ExtractNextSeq(const string& eventsJson)
	{
		const size_t pos = eventsJson.find("\"nextSeq\":");
		CHECK(pos != string::npos);
		return strtoull(eventsJson.c_str() + pos + 10, nullptr, 10);
	}

	ULONG64 ExtractFirstConnId(const string& connJson)
	{
		const size_t activePos = connJson.find("\"active\":[");
		CHECK(activePos != string::npos);
		const size_t idPos = connJson.find("\"id\":", activePos);
		CHECK(idPos != string::npos);
		return strtoull(connJson.c_str() + idPos + 5, nullptr, 10);
	}

	void TestIpFilterParsingTransactionsAndPrecedence()
	{
		ResetMocks();

		IpCidrRule r4{}, r6{}, rmapped{}, bad{};
		CHECK(ParseIpCidrRule(L"10.0.0.0/8", r4) && r4.canonicalText == "10.0.0.0/8");
		CHECK(ParseIpCidrRule(L" 192.168.1.5 ", r4) && r4.canonicalText == "192.168.1.5/32");
		CHECK(ParseIpCidrRule(L"2001:db8::/32", r6) && r6.canonicalText == "2001:db8::/32");
		CHECK(ParseIpCidrRule(L"[::ffff:8.8.8.8]", rmapped) && rmapped.family == AF_INET && rmapped.canonicalText == "8.8.8.8/32");
		CHECK(!ParseIpCidrRule(L"", bad));
		CHECK(!ParseIpCidrRule(L"999.0.0.1", bad));
		CHECK(!ParseIpCidrRule(L"1.2.3.4/33", bad));
		CHECK(!ParseIpCidrRule(L"1.2.3.4/", bad));
		CHECK(!ParseIpCidrRule(L"1.2.3.4/1/2", bad));

		SOCKADDR_IN v4{};
		v4.sin_family = AF_INET;
		InetPtonW(AF_INET, L"192.168.1.5", &v4.sin_addr);
		v4.sin_port = htons(443);

		SOCKADDR_IN6 v4Mapped{};
		v4Mapped.sin6_family = AF_INET6;
		v4Mapped.sin6_addr.u.Byte[10] = 0xFF;
		v4Mapped.sin6_addr.u.Byte[11] = 0xFF;
		memcpy(v4Mapped.sin6_addr.u.Byte + 12, &v4.sin_addr, 4);
		v4Mapped.sin6_port = htons(443);

		SOCKADDR_IN6 v6{};
		v6.sin6_family = AF_INET6;
		InetPtonW(AF_INET6, L"2001:db8::42", &v6.sin6_addr);
		v6.sin6_port = htons(8443);

		IpCidrRule allV6{};
		CHECK(ParseIpCidrRule(L"::/0", allV6));
		CHECK(MatchesIpCidrRule(reinterpret_cast<const sockaddr*>(&v4), r4));
		CHECK(MatchesIpCidrRule(reinterpret_cast<const sockaddr*>(&v4Mapped), r4));
		CHECK(!MatchesIpCidrRule(reinterpret_cast<const sockaddr*>(&v4Mapped), allV6));
		CHECK(MatchesIpCidrRule(reinterpret_cast<const sockaddr*>(&v6), r6));
		CHECK(MatchesIpCidrRule(reinterpret_cast<const sockaddr*>(&v6), allV6));

		IpCidrRule cidr198{}, cidr198Bypass{};
		CHECK(ParseIpCidrRule(L"198.51.100.0/24", cidr198));
		CHECK(ParseIpCidrRule(L"198.51.100.99", cidr198Bypass));
		vector<IpCidrRule> bypassVec{ cidr198Bypass };
		vector<IpCidrRule> handleVec{ cidr198 };

		SOCKADDR_IN targetAllowed{};
		targetAllowed.sin_family = AF_INET;
		InetPtonW(AF_INET, L"198.51.100.1", &targetAllowed.sin_addr);
		SOCKADDR_IN targetBypassed{};
		targetBypassed.sin_family = AF_INET;
		InetPtonW(AF_INET, L"198.51.100.99", &targetBypassed.sin_addr);
		SOCKADDR_IN targetOutside{};
		targetOutside.sin_family = AF_INET;
		InetPtonW(AF_INET, L"203.0.113.5", &targetOutside.sin_addr);

		CHECK(EvaluateIpFilter(reinterpret_cast<const sockaddr*>(&targetAllowed), bypassVec, handleVec).action == IpFilterAction::Proxy);
		CHECK(EvaluateIpFilter(reinterpret_cast<const sockaddr*>(&targetBypassed), bypassVec, handleVec).action == IpFilterAction::BypassByRule);
		CHECK(EvaluateIpFilter(reinterpret_cast<const sockaddr*>(&targetOutside), bypassVec, handleVec).action == IpFilterAction::BypassNotInHandleList);

		// Same candidates as ProcessDriverTests: regex_search is not a basename comparison.
		auto matches = [](const wchar_t* pattern, const wchar_t* path)
		{
			CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
			CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(pattern)) == TRUE);
			return ClassifyProcessRules(ProcessInfo{ path }, false, {}).handle;
		};
		CHECK(matches(LR"(game\.exe$)", LR"(C:\Games\othergame.exe)"));
		CHECK(!matches(LR"(\\game\.exe$)", LR"(C:\Games\othergame.exe)"));
		CHECK(matches(LR"(\\game\.exe$)", LR"(D:\Other\GAME.EXE)"));
		CHECK(matches(LR"(^C:\\Games\\game\.exe$)", LR"(C:\Games\GAME.EXE)"));
		CHECK(!matches(LR"(^C:\\Games\\game\.exe$)", LR"(D:\Other\game.exe)"));

		// Commit without begin must fail cleanly.
		CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")) == FALSE);

		// Atomic rule transaction preserves live rules until commit.
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDIP, const_cast<LPWSTR>(L"not-a-cidr")) == FALSE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 1);
			CHECK(handleIpList.empty());
		}

		// Start fresh transaction & commit.
		CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_ADDIP, const_cast<LPWSTR>(L"198.51.100.0/24")) == TRUE);
		CHECK(aio_dial(AIO_BYPIP, const_cast<LPWSTR>(L"198.51.100.99/32")) == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleIpList.empty());
		}
		CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")) == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 1);
			CHECK(handleIpList.size() == 1);
			CHECK(bypassIpList.size() == 1);
		}

		// Integration check: tcpConnectRequest & udpSend with DNS precedence
		MockSocks5Server socks("", "");
		const wstring portStr = to_wstring(socks.Port());
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(portStr.c_str())) == TRUE);
		CHECK(aio_dial(AIO_FILTERLOOPBACK, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERINTRANET, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_TRACKCONNECTIONS, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_TRACKUNMATCHED, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_init() == TRUE);

		const ULONG64 startSeq = ExtractNextSeq(DrainEventsJson(0));
		auto makeTcpConn = [](USHORT localPort, const wchar_t* remoteIp, USHORT remotePort)
		{
			SOCKADDR_IN local{};
			local.sin_family = AF_INET;
			local.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
			local.sin_port = htons(localPort);
			SOCKADDR_IN remote{};
			remote.sin_family = AF_INET;
			InetPtonW(AF_INET, remoteIp, &remote.sin_addr);
			remote.sin_port = htons(remotePort);
			return pair<SOCKADDR_IN, SOCKADDR_IN>{ local, remote };
		};

		NF_TCP_CONN_INFO tcpInfo{};
		tcpInfo.processId = GetCurrentProcessId() + 70001;
		tcpInfo.ip_family = AF_INET;

		auto cAllow = makeTcpConn(41001, L"198.51.100.1", 443);
		memcpy(tcpInfo.localAddress, &cAllow.first, sizeof(SOCKADDR_IN));
		memcpy(tcpInfo.remoteAddress, &cAllow.second, sizeof(SOCKADDR_IN));
		tcpConnectRequest(701, &tcpInfo);

		auto cByp = makeTcpConn(41002, L"198.51.100.99", 443);
		memcpy(tcpInfo.localAddress, &cByp.first, sizeof(SOCKADDR_IN));
		memcpy(tcpInfo.remoteAddress, &cByp.second, sizeof(SOCKADDR_IN));
		tcpConnectRequest(702, &tcpInfo);

		auto cOut = makeTcpConn(41003, L"203.0.113.5", 80);
		memcpy(tcpInfo.localAddress, &cOut.first, sizeof(SOCKADDR_IN));
		memcpy(tcpInfo.remoteAddress, &cOut.second, sizeof(SOCKADDR_IN));
		tcpConnectRequest(703, &tcpInfo);

		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(find(g_disabledTcpEndpoints.begin(), g_disabledTcpEndpoints.end(), 701) == g_disabledTcpEndpoints.end());
			CHECK(find(g_disabledTcpEndpoints.begin(), g_disabledTcpEndpoints.end(), 702) != g_disabledTcpEndpoints.end());
			CHECK(find(g_disabledTcpEndpoints.begin(), g_disabledTcpEndpoints.end(), 703) != g_disabledTcpEndpoints.end());
		}

		// A proven non-match goes direct. Unknown ownership within scope fails closed.
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessNames[0xfffffff1] = L"C:\\Games\\unrelated.exe";
			g_mockProcessNames[0xfffffff2] = L"Unknown";
		}
		auto miss = tcpInfo;
		miss.processId = 0xfffffff1;
		memcpy(miss.remoteAddress, &cAllow.second, sizeof(SOCKADDR_IN));
		tcpConnectRequest(704, &miss);
		CHECK(miss.filteringFlag != NF_BLOCK);
		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(find(g_disabledTcpEndpoints.begin(), g_disabledTcpEndpoints.end(), 704) != g_disabledTcpEndpoints.end());
		}
		miss.processId = 0xfffffff2;
		tcpConnectRequest(705, &miss);
		CHECK(miss.filteringFlag == NF_BLOCK);
		miss.filteringFlag = 0;
		memcpy(miss.remoteAddress, &cOut.second, sizeof(SOCKADDR_IN));
		tcpConnectRequest(706, &miss);
		CHECK(miss.filteringFlag != NF_BLOCK);

		// Clean up un-accepted endpoint 701
		memcpy(tcpInfo.localAddress, &cAllow.first, sizeof(SOCKADDR_IN));
		tcpClosed(701, &tcpInfo);

		// UDP DNS to 8.8.8.8:53 must hit DNS path (!filterDNS -> nf_udpPostSend -> DNS_DIRECT), not !HandleIPs bypass
		NF_UDP_CONN_INFO udpInfo{};
		udpInfo.processId = GetCurrentProcessId() + 70001;
		udpInfo.ip_family = AF_INET;
		udpCreated(801, &udpInfo);

		SOCKADDR_IN6 dnsTgt{};
		auto* dns4 = reinterpret_cast<SOCKADDR_IN*>(&dnsTgt);
		dns4->sin_family = AF_INET;
		InetPtonW(AF_INET, L"8.8.8.8", &dns4->sin_addr);
		dns4->sin_port = htons(53);
		const auto dnsPkt = BuildDnsPacket(0x1122);
		udpSend(801, reinterpret_cast<const unsigned char*>(&dnsTgt), dnsPkt.data(), static_cast<int>(dnsPkt.size()), nullptr);

		// Disabled DNS also bypasses in-scope UDP/53. Omitting -dns in WDSocks does not.
		InetPtonW(AF_INET, L"198.51.100.1", &dns4->sin_addr);
		udpSend(801, reinterpret_cast<const unsigned char*>(&dnsTgt), dnsPkt.data(), static_cast<int>(dnsPkt.size()), nullptr);

		SOCKADDR_IN6 bypTgt{};
		auto* byp4 = reinterpret_cast<SOCKADDR_IN*>(&bypTgt);
		byp4->sin_family = AF_INET;
		InetPtonW(AF_INET, L"198.51.100.99", &byp4->sin_addr);
		byp4->sin_port = htons(7777);
		const char udpMsg[] = "bypass-ip-udp";
		udpSend(801, reinterpret_cast<const unsigned char*>(&bypTgt), udpMsg, static_cast<int>(sizeof(udpMsg) - 1), nullptr);

		{
			lock_guard<mutex> lg(g_mockLock);
			CHECK(g_directUdpSends == 3);
		}
		CHECK(aio_dial(AIO_FILTERDNS, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_DNSPROX, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_DNSHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_DNSPORT, const_cast<LPWSTR>(L"5353")) == TRUE);
		dns4->sin_port = htons(53);
		InetPtonW(AF_INET, L"127.0.0.1", &dns4->sin_addr);
		const ULONG64 dnsSeq = ExtractNextSeq(DrainEventsJson(0));
		udpSend(801, reinterpret_cast<const unsigned char*>(&dnsTgt), dnsPkt.data(), static_cast<int>(dnsPkt.size()), nullptr);
		const string redirectedDnsEvents = DrainEventsJson(dnsSeq);
		CHECK(redirectedDnsEvents.find("\"action\":\"DNS_DIRECT\"") != string::npos);
		CHECK(redirectedDnsEvents.find("\"action\":\"DNS_PROXY\"") == string::npos);
		udpClosed(801, &udpInfo);

		const string evJson = DrainEventsJson(startSeq);
		CHECK(evJson.find("\"action\":\"PROXY\"") != string::npos);
		CHECK(evJson.find("\"198.51.100.0/24\"") != string::npos);
		CHECK(evJson.find("\"action\":\"BYPASS_IP\"") != string::npos);
		CHECK(evJson.find("\"198.51.100.99/32\"") != string::npos);
		CHECK(evJson.find("\"!HandleIPs\"") != string::npos);
		CHECK(evJson.find("\"action\":\"DNS_DIRECT\"") != string::npos);

		aio_free();
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		socks.Stop();

		puts("[PASS] TestIpFilterParsingTransactionsAndPrecedence");
	}

	void TestSelectProcessRouteCandidates()
	{
		auto makeRule = [](const wchar_t* value)
		{
			IpCidrRule rule{};
			CHECK(ParseIpCidrRule(value, rule));
			return rule;
		};
		auto makeRoute = [](unsigned int modeId, USHORT tcpPort, USHORT udpPort)
		{
			auto route = make_shared<ProcessRoute>();
			route->modeId = modeId;
			route->tcpPort = tcpPort;
			route->udpPort = udpPort;
			return route;
		};
		auto makeTargetV4 = [](const wchar_t* ip, USHORT port)
		{
			SOCKADDR_IN target{};
			target.sin_family = AF_INET;
			CHECK(InetPtonW(AF_INET, ip, &target.sin_addr) == 1);
			target.sin_port = htons(port);
			return target;
		};

		const auto routeA = makeRoute(10, 11000, 12000);
		routeA->handleIpList.push_back(makeRule(L"198.51.100.0/24"));
		routeA->bypassIpList.push_back(makeRule(L"198.51.100.99/32"));

		const auto routeB = makeRoute(20, 21000, 22000);
		routeB->handleIpList.push_back(makeRule(L"203.0.113.0/24"));
		routeB->bypassIpList.push_back(makeRule(L"203.0.113.99/32"));

		const auto routeFallback = makeRoute(30, 31000, 0);
		const auto routeDirect = makeRoute(40, 0, 0);
		const ProcessRouteMatches candidates{ {routeA, "a"}, {routeB, "b"} };
		const ProcessRouteMatches candidatesWithFallback{ {routeA, "a"}, {routeB, "b"}, {routeFallback, "fallback"} };

		const SOCKADDR_IN targetA1 = makeTargetV4(L"198.51.100.1", 443);
		const SOCKADDR_IN targetA99 = makeTargetV4(L"198.51.100.99", 443);
		const SOCKADDR_IN targetB5 = makeTargetV4(L"203.0.113.5", 443);
		const SOCKADDR_IN targetB99 = makeTargetV4(L"203.0.113.99", 443);
		const SOCKADDR_IN targetOutside = makeTargetV4(L"192.0.2.5", 443);

		auto decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&targetA1), false);
		CHECK(decision.modeId == 10);
		CHECK(decision.port == 11000);
		CHECK(decision.ip.action == IpFilterAction::Proxy);
		CHECK(decision.ip.matchedRule == "198.51.100.0/24");

		decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&targetA1), true);
		CHECK(decision.modeId == 10);
		CHECK(decision.port == 12000);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&targetA99), false);
		CHECK(decision.modeId == 0);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::BypassByRule);
		CHECK(decision.ip.matchedRule == "198.51.100.99/32");

		decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&targetB5), false);
		CHECK(decision.modeId == 20);
		CHECK(decision.port == 21000);
		CHECK(decision.ip.action == IpFilterAction::Proxy);
		CHECK(decision.ip.matchedRule == "203.0.113.0/24");

		SOCKADDR_IN6 mappedTargetB5{};
		mappedTargetB5.sin6_family = AF_INET6;
		CHECK(InetPtonW(AF_INET6, L"::ffff:203.0.113.5", &mappedTargetB5.sin6_addr) == 1);
		mappedTargetB5.sin6_port = htons(443);
		decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&mappedTargetB5), true);
		CHECK(decision.modeId == 20);
		CHECK(decision.port == 22000);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&targetB99), true);
		CHECK(decision.modeId == 0);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::BypassByRule);
		CHECK(decision.ip.matchedRule == "203.0.113.99/32");

		decision = SelectProcessRoute(candidates, reinterpret_cast<const sockaddr*>(&targetOutside), false);
		CHECK(decision.modeId == 0);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::BypassNotInHandleList);

		decision = SelectProcessRoute(candidatesWithFallback, reinterpret_cast<const sockaddr*>(&targetOutside), false);
		CHECK(decision.modeId == 30);
		CHECK(decision.port == 31000);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		decision = SelectProcessRoute(candidatesWithFallback, reinterpret_cast<const sockaddr*>(&targetOutside), true);
		CHECK(decision.modeId == 30);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		const ProcessRouteMatches directCandidates{ {routeDirect, "direct"} };
		decision = SelectProcessRoute(directCandidates, reinterpret_cast<const sockaddr*>(&targetOutside), false);
		CHECK(decision.modeId == 40);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::Proxy);
		decision = SelectProcessRoute(directCandidates, reinterpret_cast<const sockaddr*>(&targetOutside), true);
		CHECK(decision.modeId == 40);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		const ProcessRouteMatches withNull{ {}, {routeA, "a"}, {routeB, "b"} };
		decision = SelectProcessRoute(withNull, reinterpret_cast<const sockaddr*>(&targetA1), false);
		CHECK(decision.modeId == 10);
		CHECK(decision.port == 11000);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		puts("[PASS] TestSelectProcessRouteCandidates");
	}

	void TestRouteRuleTransactionsAndAtomicity()
	{
		ResetMocks();

		auto dial = [](int command, const wchar_t* value)
		{
			return aio_dial(command, const_cast<LPWSTR>(value));
		};
		auto verifyRoutedGameConfig = []()
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 4);
			CHECK(bypassList.size() == 2);
			CHECK(handleIpList.empty());
			CHECK(bypassIpList.empty());

			CHECK(handleList[0].route != nullptr);
			CHECK(handleList[0].route->modeId == 10);
			CHECK(handleList[0].route->tcpPort == 11000);
			CHECK(handleList[0].route->udpPort == 12000);
			CHECK(handleList[0].route->handleIpList.size() == 1);
			CHECK(handleList[0].route->handleIpList[0].canonicalText == "198.51.100.0/24");
			CHECK(handleList[0].route->bypassIpList.size() == 1);
			CHECK(handleList[0].route->bypassIpList[0].canonicalText == "198.51.100.99/32");

			CHECK(handleList[1].route != nullptr);
			CHECK(handleList[1].route->modeId == 20);
			CHECK(handleList[1].route->tcpPort == 21000);
			CHECK(handleList[1].route->udpPort == 22000);
			CHECK(handleList[1].route->handleIpList.size() == 1);
			CHECK(handleList[1].route->handleIpList[0].canonicalText == "203.0.113.0/24");
			CHECK(handleList[1].route->bypassIpList.size() == 1);
			CHECK(handleList[1].route->bypassIpList[0].canonicalText == "203.0.113.99/32");

			CHECK(handleList[2].route != nullptr);
			CHECK(handleList[2].route->modeId == 30);
			CHECK(handleList[2].route->tcpPort == 31000);
			CHECK(handleList[2].route->udpPort == 0);
			CHECK(handleList[2].route->handleIpList.empty());
			CHECK(handleList[2].route->bypassIpList.empty());
			CHECK(handleList[3].route == handleList[2].route);
			CHECK(handleList[2].patternUtf8 == "game\\.exe$");
			CHECK(handleList[3].patternUtf8 == "game-helper\\.exe$");

			CHECK(bypassList[0].patternUtf8 == "launcher\\.exe$");
			CHECK(bypassList[0].route == nullptr);
			CHECK(bypassList[1].patternUtf8 == "global-bypass\\.exe$");
			CHECK(bypassList[1].route == nullptr);
		};

		CHECK(aio_dial(AIO_ROUTE, nullptr) == FALSE);
		CHECK(dial(AIO_ROUTE, L"10 11000 12000") == FALSE);

		// No AIO_ROUTE keeps the original single-node rule path.
		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_CLRIP, L"") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"legacy\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"198.51.100.0/24") == TRUE);
		CHECK(dial(AIO_BYPIP, L"198.51.100.99/32") == TRUE);
		CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 1);
			CHECK(handleList[0].patternUtf8 == "legacy\\.exe$");
			CHECK(handleList[0].route == nullptr);
			CHECK(bypassList.empty());
			CHECK(handleIpList.size() == 1);
			CHECK(bypassIpList.size() == 1);
		}

		// Stage several groups for the same process without changing live rules.
		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_CLRIP, L"") == TRUE);
		CHECK(dial(AIO_BYPNAME, L"launcher\\.exe$") == TRUE);
		CHECK(dial(AIO_ROUTE, L"10 11000 12000") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"^game\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"198.51.100.0/24") == TRUE);
		CHECK(dial(AIO_BYPIP, L"198.51.100.99/32") == TRUE);
		CHECK(dial(AIO_ROUTE, L"20 21000 22000") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"game\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"203.0.113.0/24") == TRUE);
		CHECK(dial(AIO_BYPIP, L"203.0.113.99/32") == TRUE);
		CHECK(dial(AIO_ROUTE, L"30 31000 0") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"game\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"game-helper\\.exe$") == TRUE);
		CHECK(dial(AIO_BYPNAME, L"global-bypass\\.exe$") == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 1);
			CHECK(handleList[0].patternUtf8 == "legacy\\.exe$");
			CHECK(handleList[0].route == nullptr);
			CHECK(bypassList.empty());
			CHECK(handleIpList.size() == 1);
			CHECK(bypassIpList.size() == 1);
		}
		CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		verifyRoutedGameConfig();

		const auto game = ClassifyProcessRules(ProcessInfo{ L"game.exe" }, false, {});
		const auto& gameRoutes = game.routes;
		CHECK(gameRoutes.size() == 3);
		CHECK(game.matchedRule == "^game\\.exe$");

		auto makeTargetV4 = [](const wchar_t* ip, USHORT port)
		{
			SOCKADDR_IN target{};
			target.sin_family = AF_INET;
			CHECK(InetPtonW(AF_INET, ip, &target.sin_addr) == 1);
			target.sin_port = htons(port);
			return target;
		};
		const SOCKADDR_IN targetA1 = makeTargetV4(L"198.51.100.1", 443);
		const SOCKADDR_IN targetB5 = makeTargetV4(L"203.0.113.5", 443);
		const SOCKADDR_IN targetB99 = makeTargetV4(L"203.0.113.99", 443);
		const SOCKADDR_IN targetOutside = makeTargetV4(L"192.0.2.5", 443);

		auto decision = SelectProcessRoute(gameRoutes, reinterpret_cast<const sockaddr*>(&targetA1), false);
		CHECK(decision.modeId == 10);
		CHECK(decision.port == 11000);
		decision = SelectProcessRoute(gameRoutes, reinterpret_cast<const sockaddr*>(&targetB5), true);
		CHECK(decision.modeId == 20);
		CHECK(decision.port == 22000);
		decision = SelectProcessRoute(gameRoutes, reinterpret_cast<const sockaddr*>(&targetB99), false);
		CHECK(decision.modeId == 0);
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::BypassByRule);
		decision = SelectProcessRoute(gameRoutes, reinterpret_cast<const sockaddr*>(&targetOutside), true);
		CHECK(decision.modeId == 30);
		CHECK(decision.ProcessRule(gameRoutes, game.matchedRule) == "game\\.exe$");
		CHECK(decision.port == 0);
		CHECK(decision.ip.action == IpFilterAction::Proxy);

		shared_ptr<const ProcessRoute> firstLiveRoute;
		{
			shared_lock<shared_mutex> sl(ruleLock);
			firstLiveRoute = handleList[0].route;
		}

		// A failed transaction is discarded and leaves the live rules untouched.
		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_CLRIP, L"") == TRUE);
		CHECK(dial(AIO_ROUTE, L"40 41000 42000") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"temp\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"192.0.2.0/24") == TRUE);
		CHECK(dial(AIO_ROUTE, L"0 41000 42000") == FALSE);
		CHECK(dial(AIO_COMMITRULES, L"") == FALSE);
		verifyRoutedGameConfig();
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList[0].route == firstLiveRoute);
		}

		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_ROUTE, L"40 41000 42000") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"temp\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"not-a-cidr") == FALSE);
		CHECK(dial(AIO_ADDNAME, L"staged-after-error\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"192.0.2.0/24") == TRUE);
		verifyRoutedGameConfig();
		CHECK(dial(AIO_COMMITRULES, L"") == FALSE);
		verifyRoutedGameConfig();

		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_ROUTE, L"40 41000 42000") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"[invalid") == FALSE);
		CHECK(dial(AIO_ADDNAME, L"ignored-after-error\\.exe$") == TRUE);
		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		verifyRoutedGameConfig();

		const wchar_t* invalidRoutes[] = {
			L"", L"1 2", L"1 2 3 4", L"0 1 2", L"-1 1 2", L"+1 1 2",
			L"1 65536 2", L"1 2 65536", L"1 x 2", L"1 2 3x", L" 1 2 3",
			L"1 2 3 ", L"1\t2 3", L"4294967296 0 0"
		};
		for (const wchar_t* spec : invalidRoutes)
		{
			CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
			CHECK(dial(AIO_ROUTE, spec) == FALSE);
			CHECK(dial(AIO_COMMITRULES, L"") == FALSE);
		}
		verifyRoutedGameConfig();

		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_ROUTE, L"0 1 2") == FALSE);
		CHECK(dial(AIO_ADDNAME, L"ignored-after-bad-route\\.exe$") == TRUE);
		CHECK(dial(AIO_COMMITRULES, L"") == FALSE);
		verifyRoutedGameConfig();

		// Boundary values are accepted and committed as a routed group.
		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_CLRIP, L"") == TRUE);
		CHECK(dial(AIO_ROUTE, L"4294967295 65535 0") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"boundary\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"192.0.2.0/24") == TRUE);
		CHECK(dial(AIO_BYPIP, L"192.0.2.99/32") == TRUE);
		CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 1);
			CHECK(handleList[0].route != nullptr);
			CHECK(handleList[0].route->modeId == (std::numeric_limits<unsigned int>::max)());
			CHECK(handleList[0].route->tcpPort == 65535);
			CHECK(handleList[0].route->udpPort == 0);
			CHECK(handleList[0].route->handleIpList.size() == 1);
			CHECK(handleList[0].route->bypassIpList.size() == 1);
			CHECK(handleIpList.empty());
			CHECK(bypassIpList.empty());
		}

		auto commitVariant = [&](int variant)
		{
			CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
			CHECK(dial(AIO_CLRNAME, L"") == TRUE);
			CHECK(dial(AIO_CLRIP, L"") == TRUE);
			if (variant == 0)
			{
				CHECK(dial(AIO_BYPNAME, L"bypass-a\\.exe$") == TRUE);
				CHECK(dial(AIO_ROUTE, L"50 5000 6000") == TRUE);
				CHECK(dial(AIO_ADDNAME, L"shared\\.exe$") == TRUE);
				CHECK(dial(AIO_ADDIP, L"198.51.100.0/24") == TRUE);
				CHECK(dial(AIO_BYPIP, L"198.51.100.99/32") == TRUE);
				CHECK(dial(AIO_ROUTE, L"51 5001 6001") == TRUE);
				CHECK(dial(AIO_ADDNAME, L"shared\\.exe$") == TRUE);
				CHECK(dial(AIO_ADDIP, L"203.0.113.0/24") == TRUE);
			}
			else
			{
				CHECK(dial(AIO_BYPNAME, L"bypass-b\\.exe$") == TRUE);
				CHECK(dial(AIO_ROUTE, L"60 7000 8000") == TRUE);
				CHECK(dial(AIO_ADDNAME, L"shared\\.exe$") == TRUE);
				CHECK(dial(AIO_ADDIP, L"192.0.2.0/24") == TRUE);
				CHECK(dial(AIO_BYPIP, L"192.0.2.99/32") == TRUE);
				CHECK(dial(AIO_ROUTE, L"61 7001 8001") == TRUE);
				CHECK(dial(AIO_ADDNAME, L"shared\\.exe$") == TRUE);
				CHECK(dial(AIO_ADDIP, L"198.18.0.0/15") == TRUE);
			}
			CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		};
		auto classifyLiveVariantLocked = []() -> int
		{
			if (handleList.size() != 2 || bypassList.size() != 1 ||
				!handleIpList.empty() || !bypassIpList.empty() ||
				handleList[0].route == nullptr || handleList[1].route == nullptr ||
				bypassList[0].route != nullptr)
				return -1;

			if (handleList[0].patternUtf8 == "shared\\.exe$" &&
				handleList[1].patternUtf8 == "shared\\.exe$" &&
				handleList[0].route->modeId == 50 && handleList[0].route->tcpPort == 5000 &&
				handleList[0].route->udpPort == 6000 && handleList[0].route->handleIpList.size() == 1 &&
				handleList[0].route->handleIpList[0].canonicalText == "198.51.100.0/24" &&
				handleList[0].route->bypassIpList.size() == 1 &&
				handleList[0].route->bypassIpList[0].canonicalText == "198.51.100.99/32" &&
				handleList[1].route->modeId == 51 && handleList[1].route->tcpPort == 5001 &&
				handleList[1].route->udpPort == 6001 && handleList[1].route->handleIpList.size() == 1 &&
				handleList[1].route->handleIpList[0].canonicalText == "203.0.113.0/24" &&
				handleList[1].route->bypassIpList.empty() &&
				bypassList[0].patternUtf8 == "bypass-a\\.exe$")
				return 0;

			if (handleList[0].patternUtf8 == "shared\\.exe$" &&
				handleList[1].patternUtf8 == "shared\\.exe$" &&
				handleList[0].route->modeId == 60 && handleList[0].route->tcpPort == 7000 &&
				handleList[0].route->udpPort == 8000 && handleList[0].route->handleIpList.size() == 1 &&
				handleList[0].route->handleIpList[0].canonicalText == "192.0.2.0/24" &&
				handleList[0].route->bypassIpList.size() == 1 &&
				handleList[0].route->bypassIpList[0].canonicalText == "192.0.2.99/32" &&
				handleList[1].route->modeId == 61 && handleList[1].route->tcpPort == 7001 &&
				handleList[1].route->udpPort == 8001 && handleList[1].route->handleIpList.size() == 1 &&
				handleList[1].route->handleIpList[0].canonicalText == "198.18.0.0/15" &&
				handleList[1].route->bypassIpList.empty() &&
				bypassList[0].patternUtf8 == "bypass-b\\.exe$")
				return 1;

			return -1;
		};

		commitVariant(0);
		atomic<bool> stopReaders{ false };
		atomic<bool> mixedSnapshot{ false };
		atomic<int> readyReaders{ 0 };
		atomic<bool> startReaders{ false };
		atomic<int> seenVariant0{ 0 };
		atomic<int> seenVariant1{ 0 };
		vector<thread> readers;
		for (int readerIndex = 0; readerIndex < 4; ++readerIndex)
		{
			readers.emplace_back([&]()
			{
				readyReaders.fetch_add(1);
				while (!startReaders.load())
					this_thread::yield();
				while (!stopReaders.load())
				{
					shared_lock<shared_mutex> sl(ruleLock);
					const int variant = classifyLiveVariantLocked();
					if (variant == 0)
						seenVariant0.fetch_add(1, memory_order_relaxed);
					else if (variant == 1)
						seenVariant1.fetch_add(1, memory_order_relaxed);
					else
						mixedSnapshot.store(true);
				}
			});
		}
		while (readyReaders.load() != 4)
			this_thread::yield();
		startReaders.store(true);

		const auto waitForSeen = [](const atomic<int>& counter, int previous)
		{
			const auto deadline = chrono::steady_clock::now() + chrono::seconds(5);
			while (counter.load(memory_order_relaxed) <= previous && chrono::steady_clock::now() < deadline)
				this_thread::yield();
			CHECK(counter.load(memory_order_relaxed) > previous);
		};

		waitForSeen(seenVariant0, 0);
		for (int iteration = 1; iteration <= 20 && !mixedSnapshot.load(); ++iteration)
		{
			const int variant = iteration % 2;
			const int previous = variant == 0 ? seenVariant0.load(memory_order_relaxed)
				: seenVariant1.load(memory_order_relaxed);
			commitVariant(variant);
			waitForSeen(variant == 0 ? seenVariant0 : seenVariant1, previous);
		}
		stopReaders.store(true);
		for (auto& reader : readers)
			reader.join();
		CHECK(!mixedSnapshot.load());
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(classifyLiveVariantLocked() == 0);
		}

		// Removing routed groups and returning to legacy rules still works.
		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_CLRIP, L"") == TRUE);
		CHECK(dial(AIO_ADDNAME, L"legacy\\.exe$") == TRUE);
		CHECK(dial(AIO_ADDIP, L"198.51.100.0/24") == TRUE);
		CHECK(dial(AIO_BYPIP, L"198.51.100.99/32") == TRUE);
		CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.size() == 1);
			CHECK(handleList[0].patternUtf8 == "legacy\\.exe$");
			CHECK(handleList[0].route == nullptr);
			CHECK(bypassList.empty());
			CHECK(handleIpList.size() == 1);
			CHECK(bypassIpList.size() == 1);
		}

		CHECK(dial(AIO_BEGINRULES, L"") == TRUE);
		CHECK(dial(AIO_CLRNAME, L"") == TRUE);
		CHECK(dial(AIO_CLRIP, L"") == TRUE);
		CHECK(dial(AIO_COMMITRULES, L"") == TRUE);
		{
			shared_lock<shared_mutex> sl(ruleLock);
			CHECK(handleList.empty());
			CHECK(bypassList.empty());
			CHECK(handleIpList.empty());
			CHECK(bypassIpList.empty());
		}

		puts("[PASS] TestRouteRuleTransactionsAndAtomicity");
	}

	void TestConnectionTrackingBytesCloseAndJsonApis()
	{
		ResetMocks();
		aio_clearClosedConnections();

		USHORT echoTcpPort = 0;
		SOCKET echoTcpListener = CreateLoopbackTcpListener(echoTcpPort);
		thread echoTcpThread([echoTcpListener]()
		{
			SOCKET c = accept(echoTcpListener, NULL, NULL);
			if (c == INVALID_SOCKET)
				return;
			char buf[256];
			for (;;)
			{
				const int n = recv(c, buf, sizeof(buf), 0);
				if (n <= 0)
					break;
				if (!SendAllSock(c, buf, n))
					break;
			}
			closesocket(c);
		});

		MockSocks5Server socks("", "");
		const wstring socksPortStr = to_wstring(socks.Port());
		CHECK(aio_dial(AIO_TGTHOST, const_cast<LPWSTR>(L"127.0.0.1")) == TRUE);
		CHECK(aio_dial(AIO_TGTPORT, const_cast<LPWSTR>(socksPortStr.c_str())) == TRUE);
		CHECK(aio_dial(AIO_CLRNAME, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_ADDNAME, const_cast<LPWSTR>(L"game\\.exe$")) == TRUE);
		CHECK(aio_dial(AIO_TRACKCONNECTIONS, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_TRACKUNMATCHED, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERLOOPBACK, const_cast<LPWSTR>(L"false")) == TRUE);
		CHECK(aio_dial(AIO_FILTERTCP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_dial(AIO_FILTERUDP, const_cast<LPWSTR>(L"true")) == TRUE);
		CHECK(aio_init() == TRUE);

		ULONG64 seqCursor = ExtractNextSeq(DrainEventsJson(0));

		// 1. Live TCP connection tracking + byte counts + active close
		SOCKET localClient = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP);
		CHECK(localClient != INVALID_SOCKET);
		SOCKADDR_IN localBind{};
		localBind.sin_family = AF_INET;
		localBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(localClient, reinterpret_cast<PSOCKADDR>(&localBind), sizeof(localBind)) == 0);

		SOCKADDR_IN localBound{};
		int localBoundLen = sizeof(localBound);
		CHECK(getsockname(localClient, reinterpret_cast<PSOCKADDR>(&localBound), &localBoundLen) == 0);

		SOCKADDR_IN targetAddr{};
		targetAddr.sin_family = AF_INET;
		targetAddr.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		targetAddr.sin_port = htons(echoTcpPort);

		NF_TCP_CONN_INFO connInfo{};
		connInfo.processId = GetCurrentProcessId() + 70002;
		connInfo.ip_family = AF_INET;
		memcpy(connInfo.localAddress, &localBound, sizeof(SOCKADDR_IN));
		memcpy(connInfo.remoteAddress, &targetAddr, sizeof(SOCKADDR_IN));
		tcpConnectRequest(901, &connInfo);

		SOCKADDR_IN proxyListen{};
		proxyListen.sin_family = AF_INET;
		proxyListen.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		proxyListen.sin_port = tcpListen.load();
		CHECK(connect(localClient, reinterpret_cast<PSOCKADDR>(&proxyListen), sizeof(proxyListen)) == 0);

		const char tcpMsg[] = "track-tcp-bytes-12345";
		CHECK(SendAllSock(localClient, tcpMsg, static_cast<int>(sizeof(tcpMsg) - 1)));
		char tcpEcho[64]{};
		CHECK(RecvExactSock(localClient, tcpEcho, static_cast<int>(sizeof(tcpMsg) - 1)));
		CHECK(string(tcpEcho, sizeof(tcpMsg) - 1) == tcpMsg);

		// Give IOCP worker a moment to finish updating bytes
		this_thread::sleep_for(chrono::milliseconds(30));
		const string activeJson = QueryConnectionsJson();
		CHECK(activeJson.find("\"protocol\":\"TCP\"") != string::npos);
		CHECK(activeJson.find("\"state\":\"Active\"") != string::npos);
		CHECK(activeJson.find("\"processName\":\"game.exe\"") != string::npos);
		const ULONG64 connId = ExtractFirstConnId(activeJson);
		CHECK(connId > 0);
		CHECK(activeJson.find("\"upBytes\":21") != string::npos);
		CHECK(activeJson.find("\"downBytes\":21") != string::npos);

		// Force-close connection via exported API
		CHECK(aio_closeConnection(connId) == TRUE);
		this_thread::sleep_for(chrono::milliseconds(30));

		const string closedJson = QueryConnectionsJson();
		CHECK(closedJson.find("\"active\":[]") != string::npos);
		CHECK(closedJson.find("\"closeReason\":\"Closed by user\"") != string::npos);

		closesocket(localClient);

		// 2. TrackUnmatched toggle + 10s event deduplication for BYPASS_PROC
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessName = L"C:\\Tools\\otherapp.exe";
		}
		NF_TCP_CONN_INFO unmatchedInfo{};
		unmatchedInfo.processId = GetCurrentProcessId() + 70003;
		unmatchedInfo.ip_family = AF_INET;
		memcpy(unmatchedInfo.localAddress, &localBound, sizeof(SOCKADDR_IN));
		memcpy(unmatchedInfo.remoteAddress, &targetAddr, sizeof(SOCKADDR_IN));
		tcpConnectRequest(902, &unmatchedInfo);

		string evBatch1 = DrainEventsJson(seqCursor);
		seqCursor = ExtractNextSeq(evBatch1);
		CHECK(evBatch1.find("BYPASS_PROC") == string::npos);

		CHECK(aio_dial(AIO_TRACKUNMATCHED, const_cast<LPWSTR>(L"true")) == TRUE);
		tcpConnectRequest(903, &unmatchedInfo);
		tcpConnectRequest(904, &unmatchedInfo); // duplicate within 10s -> deduplicated
		string evBatch2 = DrainEventsJson(seqCursor);
		seqCursor = ExtractNextSeq(evBatch2);
		const size_t firstBypassPos = evBatch2.find("BYPASS_PROC");
		CHECK(firstBypassPos != string::npos);
		CHECK(evBatch2.find("BYPASS_PROC", firstBypassPos + 1) == string::npos);

		// 3. Proxied UDP flow tracking + upload/download byte counts + udpClosed
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockProcessName = L"C:\\Games\\game.exe";
		}
		SOCKET echoUdp = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
		CHECK(echoUdp != INVALID_SOCKET);
		SOCKADDR_IN echoUdpBind{};
		echoUdpBind.sin_family = AF_INET;
		echoUdpBind.sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		CHECK(::bind(echoUdp, reinterpret_cast<PSOCKADDR>(&echoUdpBind), sizeof(echoUdpBind)) == 0);
		const USHORT echoUdpPort = GetBoundPort(echoUdp);
		atomic<bool> stopEchoUdp{ false };
		thread echoUdpThread([&]()
		{
			char buf[512];
			SOCKADDR_IN from{};
			int fromLen = sizeof(from);
			while (!stopEchoUdp.load())
			{
				const int n = recvfrom(echoUdp, buf, sizeof(buf), 0, reinterpret_cast<PSOCKADDR>(&from), &fromLen);
				if (n <= 0)
					break;
				sendto(echoUdp, buf, n, 0, reinterpret_cast<PSOCKADDR>(&from), fromLen);
			}
		});

		NF_UDP_CONN_INFO udpConnInfo{};
		udpConnInfo.processId = GetCurrentProcessId() + 70004;
		udpConnInfo.ip_family = AF_INET;
		udpCreated(950, &udpConnInfo);
		// A socket can be unbound at creation; query the assigned port on first traffic.
		reinterpret_cast<sockaddr_in*>(udpConnInfo.localAddress)->sin_port = htons(50123);
		{
			lock_guard<mutex> lg(g_mockLock);
			g_mockUdpInfo[950] = udpConnInfo;
		}

		SOCKADDR_IN6 udpTarget{};
		auto* udpT4 = reinterpret_cast<SOCKADDR_IN*>(&udpTarget);
		udpT4->sin_family = AF_INET;
		udpT4->sin_addr.S_un.S_addr = htonl(INADDR_LOOPBACK);
		udpT4->sin_port = htons(echoUdpPort);
		// Change the IP match after enqueue but before the worker can dequeue.
		socks.beforeNextUdpReply = []()
		{
			CHECK(aio_dial(AIO_ADDIP, const_cast<LPWSTR>(L"127.0.0.1/32")) == TRUE);
		};
		const char udpPayload[] = "udp-bytes-9";
		udpSend(950, reinterpret_cast<const unsigned char*>(&udpTarget), udpPayload, static_cast<int>(sizeof(udpPayload) - 1), nullptr);
		{
			unique_lock<mutex> ul(g_mockLock);
			const bool gotUdp = g_mockCv.wait_for(ul, chrono::seconds(5), []() { return !g_udpReceives.empty(); });
			CHECK(gotUdp);
		}

		const string udpActiveJson = QueryConnectionsJson();
		CHECK(udpActiveJson.find("\"protocol\":\"UDP\"") != string::npos);
		CHECK(udpActiveJson.find("\"upBytes\":11") != string::npos);
		CHECK(udpActiveJson.find("\"downBytes\":11") != string::npos);
		CHECK(udpActiveJson.find("\"localPort\":50123") != string::npos);
		CHECK(udpActiveJson.find(R"("matchedRule":"127.0.0.1/32","ruleSource":"IP.Handle")") < udpActiveJson.find("\"closed\":"));

		// Apply an IP bypass while the socket is still open; close the old proxy record immediately.
		CHECK(aio_dial(AIO_BEGINRULES, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(aio_dial(AIO_BYPIP, const_cast<LPWSTR>(L"127.0.0.1/32")) == TRUE);
		CHECK(aio_dial(AIO_COMMITRULES, const_cast<LPWSTR>(L"")) == TRUE);
		CHECK(QueryConnectionsJson().find("\"active\":[]") != string::npos);
		CHECK(QueryConnectionsJson().find("UDP IP rule changed") != string::npos);
		CHECK(aio_dial(AIO_CLRIP, const_cast<LPWSTR>(L"")) == TRUE);
		const auto* targetBytes = reinterpret_cast<const unsigned char*>(&udpTarget);
		const int payloadLen = static_cast<int>(sizeof(udpPayload) - 1);
		auto sendAndWait = [&](ENDPOINT_ID id)
		{
			{
				lock_guard<mutex> lg(g_mockLock);
				g_udpReceives.clear();
			}
			udpSend(id, targetBytes, udpPayload, payloadLen, nullptr);
			unique_lock<mutex> ul(g_mockLock);
			CHECK(g_mockCv.wait_for(ul, chrono::seconds(5), [id]() {
				return any_of(g_udpReceives.begin(), g_udpReceives.end(), [id](const auto& rec) { return rec.id == id; });
			}));
		};
		sendAndWait(950);
		const auto resumed = QueryConnectionsJson();
		CHECK(resumed.find(R"("matchedRule":"game\\.exe$","ruleSource":"Process.Handle")") < resumed.find("\"closed\":"));
		const auto peerId = ExtractFirstConnId(resumed);
		CHECK(peerId > 0);
		// Peers on one route share a relay. Other routes on that socket must survive.
		ConnectionTracker::ConnectionOpenInfo secondPeer{};
		secondPeer.protocol = ConnectionTracker::Protocol::Udp;
		secondPeer.endpointId = 950;
		secondPeer.pid = udpConnInfo.processId;
		secondPeer.localPort = 50123;
		secondPeer.remoteIp = "127.0.0.1";
		secondPeer.remotePort = echoUdpPort == 65535 ? 65534 : echoUdpPort + 1;
		CHECK(ConnectionTracker::TouchOrOpenUdpFlow(secondPeer, 1) != peerId);
		secondPeer.modeId = 7;
		secondPeer.routePort = 42001;
		secondPeer.remoteIp = "127.0.0.2";
		const auto otherRoute = ConnectionTracker::TouchOrOpenUdpFlow(secondPeer, 1);
		CHECK(aio_closeConnection(peerId) == TRUE);
		const auto remaining = QueryConnectionsJson();
		CHECK(ExtractFirstConnId(remaining) == otherRoute);
		CHECK(remaining.find("UDP relay closed by user") != string::npos);
		CHECK(!eh_closeUdpFlow(950, 0));
		CHECK(aio_closeConnection(otherRoute) == TRUE);
		CHECK(QueryConnectionsJson().find("\"active\":[]") != string::npos);
		sendAndWait(950);
		udpClosed(950, &udpConnInfo);
		const string udpClosedJson = QueryConnectionsJson();
		CHECK(udpClosedJson.find("\"active\":[]") != string::npos);
		CHECK(udpClosedJson.find("\"closeReason\":\"Socket closed\"") != string::npos);

		// A remote SOCKS5 control connection closing must close the tracked UDP flow promptly.
		udpCreated(951, &udpConnInfo);
		sendAndWait(951);
		socks.Stop();
		const auto deadline = chrono::steady_clock::now() + chrono::seconds(5);
		while (QueryConnectionsJson().find("UDP relay disconnected") == string::npos && chrono::steady_clock::now() < deadline)
			this_thread::sleep_for(chrono::milliseconds(10));
		CHECK(QueryConnectionsJson().find("UDP relay disconnected") != string::npos);
		CHECK(QueryConnectionsJson().find("\"active\":[]") != string::npos);
		udpClosed(951, &udpConnInfo);
		stopEchoUdp = true;
		closesocket(echoUdp);
		echoUdpThread.join();

		// 4. ClearClosedConnections
		aio_clearClosedConnections();
		CHECK(QueryConnectionsJson() == "{\"active\":[],\"closed\":[]}");

		aio_free();
		closesocket(echoTcpListener);
		echoTcpThread.join();
		socks.Stop();

		puts("[PASS] TestConnectionTrackingBytesCloseAndJsonApis");
	}
}

int main()
{
	WSADATA wsa{};
	CHECK(WSAStartup(MAKEWORD(2, 2), &wsa) == 0);

	TestDialValidationAndSharedRules();
	TestAioInitRollbackAndLifecycle();
	TestTcpRelayAuthPayloadHalfCloseAndCleanFree();
	TestParentProcessRuleResolution();
	TestUdpRelayNonBlockingSendOptionsAndContextLimit();
	TestIcmpSchedulerOrderingAndCancellation();
	TestDnsDirectAndProxiedMultiplexing();
	TestLifecycleDnsRefCountBypassLoopAndSpoofProtection();
	TestIpFilterParsingTransactionsAndPrecedence();
	TestSelectProcessRouteCandidates();
	TestRouteRuleTransactionsAndAtomicity();
	TestConnectionTrackingBytesCloseAndJsonApis();

	WSACleanup();
	puts("ALL REDIRECTOR C++ TESTS PASSED");
	return 0;
}
