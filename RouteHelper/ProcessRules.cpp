#include "../Redirector/ProcessRules.h"
#include <tlhelp32.h>
#include <algorithm>
#include <cwchar>
#include <limits>
#include <memory>
#include <vector>

namespace
{
	// One immutable set per session. Zero denotes an exclusion, positive
	// numbers index Netch's ordered routes. No driver or service is opened.
	struct Rule
	{
		std::wregex pattern;
		int group;
	};
	using RuleSet = std::vector<Rule>;
	using UniqueHandle = std::unique_ptr<void, decltype(&CloseHandle)>;

	ProcessInfo Describe(HANDLE process, const wchar_t* path, bool parents)
	{
		ProcessInfo info;
		std::wstring buffer(32768, L'\0');
		if (!path)
		{
			DWORD length = static_cast<DWORD>(buffer.size());
			if (!QueryFullProcessImageNameW(process, 0, buffer.data(), &length))
				return info;
			info.name.assign(buffer.data(), length);
		}
		else
			info.name = path;
		const DWORD n = GetLongPathNameW(info.name.c_str(), buffer.data(), static_cast<DWORD>(buffer.size()));
		if (n && n < buffer.size())
			info.name.assign(buffer.data(), n);
		if (parents)
			info.parentLoaded = ProcessRules::ReadLineage(process, info.parentId, info.createTime);
		return info;
	}

	ProcessInfo Parent(DWORD id)
	{
		UniqueHandle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, id), CloseHandle);
		if (!process)
		{
			ProcessInfo info;
			info.exited = GetLastError() == ERROR_INVALID_PARAMETER;
			return info;
		}
		auto info = Describe(process.get(), nullptr, true);
		DWORD code;
		info.exited = GetExitCodeProcess(process.get(), &code) && code != STILL_ACTIVE;
		return info;
	}

	int Match(const RuleSet& rules, const ProcessInfo& info, bool parents)
	{
		int group = 0;
		const auto result = ProcessRules::Classify(info, parents, Parent, [&](const std::wstring& path, bool) {
			for (const auto& rule : rules)
			{
				if (ProcessRules::Matches(path, rule.pattern))
				{
					group = rule.group;
					return true;
				}
			}
			return false;
		});
		return result == ProcessRules::Result::Pending ? -1 : group;
	}

	struct CandidateResult
	{
		ProcessRules::Result status = ProcessRules::Result::Unmatched;
		std::vector<int> indices;
		std::wstring parentPath;
		bool inherited = false;
	};

	bool CollectCandidates(const RuleSet& rules, const std::wstring& path, std::vector<int>& matched)
	{
		matched.clear();
		for (size_t i = 0; i < rules.size(); ++i)
		{
			if (rules[i].group == 0 && ProcessRules::Matches(path, rules[i].pattern))
			{
				matched.push_back(static_cast<int>(i));
				return true;
			}
		}

		std::vector<int> seenGroups;
		for (size_t i = 0; i < rules.size(); ++i)
		{
			const int group = rules[i].group;
			if (group <= 0)
				continue;
			if (std::find(seenGroups.begin(), seenGroups.end(), group) != seenGroups.end())
				continue;
			if (ProcessRules::Matches(path, rules[i].pattern))
			{
				seenGroups.push_back(group);
				matched.push_back(static_cast<int>(i));
			}
		}
		return !matched.empty();
	}

	CandidateResult MatchCandidates(const RuleSet& rules, const ProcessInfo& info, bool parents)
	{
		CandidateResult out;
		out.status = ProcessRules::Classify(info, parents, Parent, [&](const std::wstring& path, bool isParent) {
			out.indices.clear();
			out.parentPath.clear();
			out.inherited = false;
			if (!CollectCandidates(rules, path, out.indices))
				return false;
			if (isParent)
			{
				out.inherited = true;
				out.parentPath = path;
			}
			return true;
		});
		if (out.status != ProcessRules::Result::Matched)
		{
			out.indices.clear();
			out.parentPath.clear();
			out.inherited = false;
		}
		return out;
	}
}

extern "C" __declspec(dllexport) RuleSet* nr_create() noexcept
{
	return new (std::nothrow) RuleSet();
}

extern "C" __declspec(dllexport) void nr_free(RuleSet* rules) noexcept
{
	delete rules;
}

extern "C" __declspec(dllexport) int nr_add(RuleSet* rules, const wchar_t* pattern, int group) noexcept
{
	if (!rules || !pattern || !*pattern || group < 0)
		return 0;
	try
	{
		rules->push_back({ProcessRules::Compile(pattern), group});
		return 1;
	}
	catch (...) { return 0; }
}

// WDSocks supplies a path and a handle to the same process object it tracks.
extern "C" __declspec(dllexport) int nr_match(const RuleSet* rules, HANDLE process, const wchar_t* path, int parents) noexcept
{
	if (!rules || !path || (parents && !process))
		return -1;
	try { return Match(*rules, Describe(process, path, parents != 0), parents != 0); }
	catch (...) { return -1; }
}

extern "C" __declspec(dllexport) int nr_candidates(const RuleSet* rules, HANDLE process, const wchar_t* path, int parents, int* indices, int capacity, wchar_t* parentPath, int parentChars) noexcept
{
	if (parentPath && parentChars > 0)
		parentPath[0] = L'\0';
	if (!rules || !path || (parents && !process) || !indices || capacity <= 0)
		return -1;
	if ((parentPath == nullptr) != (parentChars == 0) || parentChars < 0)
		return -1;
	if (rules->size() > static_cast<size_t>((std::numeric_limits<int>::max)()))
		return -1;
	try
	{
		const auto result = MatchCandidates(*rules, Describe(process, path, parents != 0), parents != 0);
		if (result.status == ProcessRules::Result::Pending)
			return -1;
		if (result.status == ProcessRules::Result::Unmatched)
			return 0;
		if (result.indices.empty() || result.indices.size() > static_cast<size_t>(capacity))
			return -1;
		if (result.inherited && parentPath)
		{
			if (result.parentPath.size() >= static_cast<size_t>(parentChars))
				return -1;
			std::wmemcpy(parentPath, result.parentPath.c_str(), result.parentPath.size() + 1);
		}
		for (size_t i = 0; i < result.indices.size(); ++i)
			indices[i] = result.indices[i];
		return static_cast<int>(result.indices.size());
	}
	catch (...) { return -1; }
}

extern "C" __declspec(dllexport) int nr_running(const RuleSet* rules, int parents) noexcept
{
	if (!rules)
		return -1;
	try
	{
		const HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
		if (snapshot == INVALID_HANDLE_VALUE)
			return -1;
		UniqueHandle owned(snapshot, CloseHandle);
		PROCESSENTRY32W entry{};
		entry.dwSize = sizeof(entry);
		if (!Process32FirstW(snapshot, &entry))
			return -1;
		do
		{
			const DWORD pid = entry.th32ProcessID;
			if (pid <= 4 || pid == GetCurrentProcessId())
				continue;
			UniqueHandle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid), CloseHandle);
			if (process && Match(*rules, Describe(process.get(), nullptr, parents != 0), parents != 0) > 0)
				return static_cast<int>(pid);
		} while (Process32NextW(snapshot, &entry));
		return GetLastError() == ERROR_NO_MORE_FILES ? 0 : -1;
	}
	catch (...) { return -1; }
}
