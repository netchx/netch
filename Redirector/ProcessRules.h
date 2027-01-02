#pragma once
#include <windows.h>
#include <regex>
#include <string>
#include <string_view>

// No NF imports. Both backends search the complete image path with the same
// C++ grammar, case folding and parent priority.
struct ProcessInfo
{
	std::wstring name;
	DWORD parentId = 0;
	// Creation time (FILETIME ticks) detects a recycled parent PID.
	ULONGLONG createTime = 0;
	bool parentLoaded = false;
	bool exited = false;
};

namespace ProcessRules
{
	inline std::wregex Compile(const wchar_t* pattern)
	{
		return std::wregex(pattern, std::regex_constants::ECMAScript |
			std::regex_constants::icase | std::regex_constants::optimize);
	}

	inline bool Matches(const std::wstring& path, const std::wregex& rule)
	{
		return std::regex_search(path, rule);
	}

	inline bool Known(std::wstring_view path)
	{
		return !path.empty() && path != L"Unknown";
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

	inline bool ReadLineage(HANDLE handle, DWORD& parentId, ULONGLONG& createTime)
	{
		static const auto query = reinterpret_cast<NtQueryInformationProcessFn>(
			GetProcAddress(GetModuleHandleW(L"ntdll.dll"), "NtQueryInformationProcess"));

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

		return ok;
	}

	enum class Result { Matched, Unmatched, Pending };

	// A PID without a creation time cannot establish an inherited rule.
	template<class Load, class Match>
	Result Classify(const ProcessInfo& info, bool includeParents, const Load& load, Match match)
	{
		if (!Known(info.name))
			return Result::Pending;
		if (match(info.name, false))
			return Result::Matched;
		if (!includeParents)
			return Result::Unmatched;

		auto child = info;
		for (int depth = 0; depth < 6; ++depth)
		{
			if (!child.parentLoaded)
				return child.exited ? Result::Unmatched : Result::Pending;
			if (child.parentId == 0 || child.parentId == 4)
				break;
			auto parent = load(child.parentId);
			const bool known = child.createTime != 0 && parent.createTime != 0;
			if (parent.exited || (known && parent.createTime > child.createTime))
				break;
			if (!Known(parent.name))
				return Result::Pending;
			const bool matched = match(parent.name, true);
			if (!known)
				return matched || !parent.parentLoaded || (parent.parentId != 0 && parent.parentId != 4)
					? Result::Pending : Result::Unmatched;
			if (matched)
				return Result::Matched;
			child = std::move(parent);
		}
		return Result::Unmatched;
	}
}
