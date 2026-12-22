#include "Based.h"

atomic<bool> filterLoopback{ false };
atomic<bool> filterIntranet{ false };
atomic<bool> filterParent{ false };
atomic<bool> filterICMP{ true };
atomic<bool> filterTCP{ true };
atomic<bool> filterUDP{ true };
atomic<bool> filterDNS{ true };

atomic<DWORD> icmping{ 0 };

atomic<bool> dnsOnly{ false };
atomic<bool> dnsProx{ true };
string dnsHost = "1.1.1.1";
atomic<USHORT> dnsPort{ 53 };

wstring tgtHost = L"127.0.0.1";
wstring tgtPort = L"1080";
string tgtUsername = "";
string tgtPassword = "";
shared_mutex configLock;

atomic<bool> trackConnections{ true };
atomic<bool> trackUnmatched{ false };

// Rules are compiled when they are received from the managed UI. Matching
// against these objects avoids constructing a wregex for every socket event.
vector<ProcessRuleEntry> bypassList;
vector<ProcessRuleEntry> handleList;
vector<IpCidrRule> bypassIpList;
vector<IpCidrRule> handleIpList;
shared_mutex ruleLock;

namespace
{
	struct StagedRuleBatch
	{
		bool active = false;
		bool failed = false;
		bool clearNames = false;
		bool clearIps = false;
		vector<ProcessRuleEntry> bypassNames;
		vector<ProcessRuleEntry> handleNames;
		vector<IpCidrRule> bypassIps;
		vector<IpCidrRule> handleIps;
		shared_ptr<ProcessRoute> currentRoute;
		vector<shared_ptr<ProcessRoute>> routeGroups;
	};

	mutex g_ruleStagingMutex;
	StagedRuleBatch g_stagedRules;

	void MarkStagingFailedIfActiveLocked()
	{
		if (g_stagedRules.active)
			g_stagedRules.failed = true;
	}

	string WidePatternToUtf8(const wchar_t* value)
	{
		if (value == nullptr || *value == L'\0')
			return {};

		const int needed = WideCharToMultiByte(CP_UTF8, 0, value, -1, nullptr, 0, nullptr, nullptr);
		if (needed <= 1)
			return {};

		string utf8(static_cast<size_t>(needed - 1), '\0');
		WideCharToMultiByte(CP_UTF8, 0, value, -1, utf8.data(), needed, nullptr, nullptr);
		return utf8;
	}

	RuleOpResult AddProcessRule(const wchar_t* value, bool isBypass)
	{
		if (value == nullptr)
		{
			lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
			MarkStagingFailedIfActiveLocked();
			return RuleOpResult::Invalid;
		}

		ProcessRuleEntry entry{};
		try
		{
			// Windows paths are case-insensitive; so are the rules.
			entry.regex = wregex(value, regex_constants::ECMAScript | regex_constants::icase | regex_constants::optimize);
			entry.patternUtf8 = WidePatternToUtf8(value);
		}
		catch (const regex_error&)
		{
			lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
			MarkStagingFailedIfActiveLocked();
			return RuleOpResult::Invalid;
		}

		lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
		if (g_stagedRules.active)
		{
			if (!isBypass && g_stagedRules.currentRoute)
				entry.route = g_stagedRules.currentRoute;
			auto& target = isBypass ? g_stagedRules.bypassNames : g_stagedRules.handleNames;
			target.emplace_back(std::move(entry));
			return RuleOpResult::Staged;
		}

		unique_lock<shared_mutex> ul(ruleLock);
		auto& liveTarget = isBypass ? bypassList : handleList;
		liveTarget.emplace_back(std::move(entry));
		return RuleOpResult::Applied;
	}

	RuleOpResult AddIpRule(const wchar_t* value, bool isBypass)
	{
		if (value == nullptr)
		{
			lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
			MarkStagingFailedIfActiveLocked();
			return RuleOpResult::Invalid;
		}

		IpCidrRule rule{};
		if (!ParseIpCidrRule(value, rule))
		{
			lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
			MarkStagingFailedIfActiveLocked();
			return RuleOpResult::Invalid;
		}

		lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
		if (g_stagedRules.active)
		{
			if (g_stagedRules.currentRoute)
			{
				auto& target = isBypass ? g_stagedRules.currentRoute->bypassIpList : g_stagedRules.currentRoute->handleIpList;
				target.emplace_back(std::move(rule));
			}
			else
			{
				auto& target = isBypass ? g_stagedRules.bypassIps : g_stagedRules.handleIps;
				target.emplace_back(std::move(rule));
			}
			return RuleOpResult::Staged;
		}

		unique_lock<shared_mutex> ul(ruleLock);
		auto& liveTarget = isBypass ? bypassIpList : handleIpList;
		liveTarget.emplace_back(std::move(rule));
		return RuleOpResult::Applied;
	}
}

bool RuleBeginTransaction()
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	g_stagedRules = {};
	g_stagedRules.active = true;
	return true;
}

bool RuleCommitTransaction(bool& changed)
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	changed = false;
	if (!g_stagedRules.active || g_stagedRules.failed)
	{
		g_stagedRules = {};
		return false;
	}

	// Managed regex validation discards its batch with a fresh, empty commit.
	// Do not replace live rules or invalidate active UDP associations for it.
	if (!g_stagedRules.clearNames && !g_stagedRules.clearIps &&
		g_stagedRules.handleNames.empty() && g_stagedRules.bypassNames.empty() &&
		g_stagedRules.handleIps.empty() && g_stagedRules.bypassIps.empty())
	{
		g_stagedRules = {};
		return true;
	}

	try
	{
		vector<ProcessRuleEntry> nextBypassNames;
		vector<ProcessRuleEntry> nextHandleNames;
		vector<IpCidrRule> nextBypassIps;
		vector<IpCidrRule> nextHandleIps;

		{
			unique_lock<shared_mutex> ul(ruleLock);

			if (g_stagedRules.clearNames)
			{
				nextBypassNames = std::move(g_stagedRules.bypassNames);
				nextHandleNames = std::move(g_stagedRules.handleNames);
			}
			else
			{
				nextBypassNames = bypassList;
				nextHandleNames = handleList;
				nextBypassNames.reserve(nextBypassNames.size() + g_stagedRules.bypassNames.size());
				nextHandleNames.reserve(nextHandleNames.size() + g_stagedRules.handleNames.size());
				for (auto& entry : g_stagedRules.bypassNames)
					nextBypassNames.emplace_back(std::move(entry));
				for (auto& entry : g_stagedRules.handleNames)
					nextHandleNames.emplace_back(std::move(entry));
			}

			if (g_stagedRules.clearIps)
			{
				nextBypassIps = std::move(g_stagedRules.bypassIps);
				nextHandleIps = std::move(g_stagedRules.handleIps);
			}
			else
			{
				nextBypassIps = bypassIpList;
				nextHandleIps = handleIpList;
				nextBypassIps.reserve(nextBypassIps.size() + g_stagedRules.bypassIps.size());
				nextHandleIps.reserve(nextHandleIps.size() + g_stagedRules.handleIps.size());
				for (auto& rule : g_stagedRules.bypassIps)
					nextBypassIps.emplace_back(std::move(rule));
				for (auto& rule : g_stagedRules.handleIps)
					nextHandleIps.emplace_back(std::move(rule));
			}

			bypassList.swap(nextBypassNames);
			handleList.swap(nextHandleNames);
			bypassIpList.swap(nextBypassIps);
			handleIpList.swap(nextHandleIps);
			changed = true;
		}
	}
	catch (...)
	{
		g_stagedRules = {};
		return false;
	}

	g_stagedRules = {};
	return true;
}

void RuleResetTransaction()
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	g_stagedRules = {};
}

void RuleMarkTransactionFailed()
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	MarkStagingFailedIfActiveLocked();
}

RuleOpResult RuleClearNames()
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	if (g_stagedRules.active)
	{
		g_stagedRules.clearNames = true;
		g_stagedRules.bypassNames.clear();
		g_stagedRules.handleNames.clear();
		return RuleOpResult::Staged;
	}

	unique_lock<shared_mutex> ul(ruleLock);
	bypassList.clear();
	handleList.clear();
	return RuleOpResult::Applied;
}

RuleOpResult RuleAddBypassName(const wchar_t* value)
{
	return AddProcessRule(value, true);
}

RuleOpResult RuleAddHandleName(const wchar_t* value)
{
	return AddProcessRule(value, false);
}

RuleOpResult RuleClearIps()
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	if (g_stagedRules.active)
	{
		g_stagedRules.clearIps = true;
		g_stagedRules.bypassIps.clear();
		g_stagedRules.handleIps.clear();
		for (auto& route : g_stagedRules.routeGroups)
		{
			route->bypassIpList.clear();
			route->handleIpList.clear();
		}
		return RuleOpResult::Staged;
	}

	unique_lock<shared_mutex> ul(ruleLock);
	bypassIpList.clear();
	handleIpList.clear();
	return RuleOpResult::Applied;
}

RuleOpResult RuleAddBypassIp(const wchar_t* value)
{
	return AddIpRule(value, true);
}

RuleOpResult RuleAddHandleIp(const wchar_t* value)
{
	return AddIpRule(value, false);
}

RuleOpResult RuleStartRoute(unsigned int modeId, unsigned short tcpPort, unsigned short udpPort)
{
	lock_guard<mutex> stagingGuard(g_ruleStagingMutex);
	if (!g_stagedRules.active)
		return RuleOpResult::Invalid;
	if (modeId == 0)
	{
		g_stagedRules.failed = true;
		return RuleOpResult::Invalid;
	}

	try
	{
		auto route = make_shared<ProcessRoute>();
		route->modeId = modeId;
		route->tcpPort = tcpPort;
		route->udpPort = udpPort;
		g_stagedRules.routeGroups.push_back(route);
		g_stagedRules.currentRoute = std::move(route);
	}
	catch (...)
	{
		g_stagedRules.failed = true;
		g_stagedRules.currentRoute.reset();
		return RuleOpResult::Invalid;
	}

	return RuleOpResult::Staged;
}

NativeRouteDecision SelectProcessRoute(const ProcessRouteMatches& routes,
	const sockaddr* target, bool udp)
{
	NativeRouteDecision decision{};
	if (target == nullptr || routes.empty())
		return decision;

	for (size_t i = 0; i < routes.size(); ++i)
	{
		const auto& route = routes[i].route;
		if (!route)
			continue;

		IpFilterDecision ip = EvaluateIpFilter(target, route->bypassIpList, route->handleIpList);
		if (ip.action == IpFilterAction::BypassByRule)
		{
			decision.ip = std::move(ip);
			return decision;
		}

		if (ip.action == IpFilterAction::Proxy)
		{
			decision.matchIndex = i;
			decision.modeId = route->modeId;
			decision.port = udp ? route->udpPort : route->tcpPort;
			decision.ip = std::move(ip);
			return decision;
		}
	}

	decision.ip.action = IpFilterAction::BypassNotInHandleList;
	return decision;
}
