param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',
    [switch]$KeepTemp
)

$ErrorActionPreference = 'Stop'

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$projectPath = Join-Path $repoRoot 'RouteHelper\RouteHelper.vcxproj'
$redirectorDir = Join-Path $repoRoot 'Redirector'

function Find-VsDevShell {
    $candidates = @(
        'D:\Program Files\Microsoft Visual Studio\18\Community\Common7\Tools\Launch-VsDevShell.ps1',
        'C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\Tools\Launch-VsDevShell.ps1',
        'C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\Tools\Launch-VsDevShell.ps1'
    )
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $installPath = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null
        if ($installPath) {
            $candidates = @((Join-Path $installPath 'Common7\Tools\Launch-VsDevShell.ps1')) + $candidates
        }
    }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate)) {
            return $candidate
        }
    }
    throw 'Could not locate Launch-VsDevShell.ps1 with MSVC x64 tools.'
}

$tempRoot = Join-Path ([IO.Path]::GetTempPath()) ("netch-routehelper-test-" + [Guid]::NewGuid().ToString('N'))
$outDir = Join-Path $tempRoot 'out\'
$intDir = Join-Path $tempRoot 'int\'
$testSrc = Join-Path $tempRoot 'nr_candidates_test.cpp'
$testExe = Join-Path $tempRoot 'nr_candidates_test.exe'
$testObj = Join-Path $tempRoot 'nr_candidates_test.obj'

New-Item -ItemType Directory -Path $outDir, $intDir -Force | Out-Null

$cppSource = @'
#define NOMINMAX
#include <windows.h>
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <limits>
#include <memory>
#include <string>
#include <vector>

#include "ProcessRules.h"

namespace
{
	struct RuleSet;

	using NrCreateFn = RuleSet* (__cdecl*)();
	using NrFreeFn = void (__cdecl*)(RuleSet*);
	using NrAddFn = int (__cdecl*)(RuleSet*, const wchar_t*, int);
	using NrMatchFn = int (__cdecl*)(const RuleSet*, HANDLE, const wchar_t*, int);
	using NrRunningFn = int (__cdecl*)(const RuleSet*, int);
	using NrCandidatesFn = int (__cdecl*)(const RuleSet*, HANDLE, const wchar_t*, int, int*, int, wchar_t*, int);

	struct Api
	{
		HMODULE module = nullptr;
		NrCreateFn create = nullptr;
		NrFreeFn free = nullptr;
		NrAddFn add = nullptr;
		NrMatchFn match = nullptr;
		NrRunningFn running = nullptr;
		NrCandidatesFn candidates = nullptr;

		~Api()
		{
			if (module)
				FreeLibrary(module);
		}
	};

	struct RuleSetGuard
	{
		const Api& api;
		RuleSet* set = nullptr;
		~RuleSetGuard()
		{
			if (set)
				api.free(set);
		}
	};

	struct HandleGuard
	{
		HANDLE handle = nullptr;
		~HandleGuard()
		{
			if (handle)
				CloseHandle(handle);
		}
	};

	struct SuspendedChild
	{
		PROCESS_INFORMATION pi{};
		~SuspendedChild()
		{
			if (pi.hProcess)
			{
				TerminateProcess(pi.hProcess, 0);
				WaitForSingleObject(pi.hProcess, 5000);
				CloseHandle(pi.hProcess);
			}
			if (pi.hThread)
				CloseHandle(pi.hThread);
		}
	};

	int g_failures = 0;

	void Check(bool condition, const char* expr, int line)
	{
		if (!condition)
		{
			std::fprintf(stderr, "FAIL [line %d]: %s\n", line, expr);
			++g_failures;
		}
	}

#define CHECK(expr) Check((expr), #expr, __LINE__)

	std::wstring EscapeRegex(const std::wstring& literal)
	{
		static const wchar_t* const special = L"\\.^$|()[]{}*+?";
		std::wstring out;
		out.reserve(literal.size() * 2);
		for (wchar_t ch : literal)
		{
			if (std::wcschr(special, ch))
				out.push_back(L'\\');
			out.push_back(ch);
		}
		return out;
	}

	std::wstring CurrentImageLongPath()
	{
		std::wstring buffer(32768, L'\0');
		DWORD length = static_cast<DWORD>(buffer.size());
		CHECK(QueryFullProcessImageNameW(GetCurrentProcess(), 0, buffer.data(), &length) != FALSE);
		buffer.resize(length);
		std::wstring longBuf(32768, L'\0');
		const DWORD n = GetLongPathNameW(buffer.c_str(), longBuf.data(), static_cast<DWORD>(longBuf.size()));
		if (n && n < longBuf.size())
			buffer.assign(longBuf.data(), n);
		return buffer;
	}

	void FillStale(std::vector<wchar_t>& buf)
	{
		std::fill(buf.begin(), buf.end(), L'Z');
		if (!buf.empty())
			buf.back() = L'\0';
	}

	void TestInvalidArgumentsAndStaleReset(const Api& api)
	{
		RuleSetGuard rules{api, api.create()};
		CHECK(rules.set != nullptr);
		CHECK(api.add(rules.set, L"game\\.exe$", 1) == 1);

		int indices[4] = {-99, -99, -99, -99};
		std::vector<wchar_t> parent(64);

		FillStale(parent);
		CHECK(api.candidates(nullptr, nullptr, L"C:\\game.exe", 0, indices, 4, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, nullptr, 0, indices, 4, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 1, indices, 4, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, nullptr, 4, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, nullptr, 0, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, indices, 0, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, indices, -1, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, indices, 4, nullptr, 16) == -1);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, indices, 4, nullptr, -1) == -1);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, indices, 4, parent.data(), 0) == -1);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\game.exe", 0, indices, 4, parent.data(), -4) == -1);

		// Empty and "Unknown" paths must return -1 (Pending / indeterminate).
		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"", 0, indices, 4, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"Unknown", 0, indices, 4, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(parent[0] == L'\0');

		CHECK(indices[0] == -99 && indices[1] == -99 && indices[2] == -99 && indices[3] == -99);
	}

	void TestMatchingOrderBypassAndCapacity(const Api& api)
	{
		RuleSetGuard rules{api, api.create()};
		CHECK(rules.set != nullptr);

		// Failed nr_add calls must not consume indices.
		CHECK(api.add(rules.set, L"", 1) == 0);
		CHECK(api.add(rules.set, L"[invalid", 1) == 0);
		CHECK(api.add(rules.set, L"neg\\.exe$", -1) == 0);

		// Valid insertion order:
		// 0: group 5, "alpha"
		// 1: group 2, "game\\.exe$"
		// 2: group 2, "game" (duplicate group 2 -> must be skipped when 1 matched)
		// 3: group 7, "apps\\\\.*game"
		// 4: group 5, "game" (interleaved group 5 -> first match for group 5 when 0 didn't match)
		// 5: group 0, "bypass_game\\.exe$" (added AFTER positive groups, must still take priority!)
		// 6: group 0, "bypass_game" (second bypass -> must be ignored when 5 matched)
		CHECK(api.add(rules.set, L"alpha", 5) == 1);
		CHECK(api.add(rules.set, L"game\\.exe$", 2) == 1);
		CHECK(api.add(rules.set, L"game", 2) == 1);
		CHECK(api.add(rules.set, L"apps\\\\.*game", 7) == 1);
		CHECK(api.add(rules.set, L"game", 5) == 1);
		CHECK(api.add(rules.set, L"bypass_game\\.exe$", 0) == 1);
		CHECK(api.add(rules.set, L"bypass_game", 0) == 1);

		int indices[5] = {99, 99, 99, 99, 99};
		std::vector<wchar_t> parent(64);

		// Unmatched -> 0, indices untouched, parent cleared.
		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\Other\\tool.exe", 0, indices, 5, parent.data(), static_cast<int>(parent.size())) == 0);
		CHECK(parent[0] == L'\0');
		CHECK(indices[0] == 99);

		// Multi-route direct match (case-insensitive): expects [1, 3, 4] in nr_add order.
		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\APPS\\GAME.EXE", 0, indices, 5, parent.data(), static_cast<int>(parent.size())) == 3);
		CHECK(indices[0] == 1 && indices[1] == 3 && indices[2] == 4);
		CHECK(indices[3] == 99 && indices[4] == 99);
		CHECK(parent[0] == L'\0');

		// Exact capacity == 3 succeeds and leaves trailing sentinel intact.
		int exact[4] = {77, 77, 77, 77};
		CHECK(api.candidates(rules.set, nullptr, L"C:\\Apps\\game.exe", 0, exact, 3, nullptr, 0) == 3);
		CHECK(exact[0] == 1 && exact[1] == 3 && exact[2] == 4 && exact[3] == 77);

		// Insufficient indices capacity -> -1 and indices not mutated.
		int tooSmall[2] = {55, 55};
		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\Apps\\game.exe", 0, tooSmall, 2, parent.data(), static_cast<int>(parent.size())) == -1);
		CHECK(tooSmall[0] == 55 && tooSmall[1] == 55);
		CHECK(parent[0] == L'\0');

		// Group 0 (bypass) wins over positive groups even though added later, and returns only first bypass index (5).
		int bypassIdx[3] = {88, 88, 88};
		FillStale(parent);
		CHECK(api.candidates(rules.set, nullptr, L"C:\\Apps\\bypass_game.exe", 0, bypassIdx, 3, parent.data(), static_cast<int>(parent.size())) == 1);
		CHECK(bypassIdx[0] == 5 && bypassIdx[1] == 88 && bypassIdx[2] == 88);
		CHECK(parent[0] == L'\0');

		// Even with capacity == 1, bypass succeeds because only 1 index is returned (even though 3 proxy groups also match).
		int one[2] = {66, 66};
		CHECK(api.candidates(rules.set, nullptr, L"C:\\Apps\\bypass_game.exe", 0, one, 1, nullptr, 0) == 1);
		CHECK(one[0] == 5 && one[1] == 66);

		// When rule 0 (group 5, "alpha") matches AND rule 4 (group 5, "game") also matches, group 5 takes index 0 (not 4).
		int alphaIdx[4] = {44, 44, 44, 44};
		CHECK(api.candidates(rules.set, nullptr, L"C:\\Apps\\alpha_game.exe", 0, alphaIdx, 4, nullptr, 0) == 3);
		CHECK(alphaIdx[0] == 0 && alphaIdx[1] == 1 && alphaIdx[2] == 3 && alphaIdx[3] == 44);
	}

	void TestParentInheritanceAndBuffers(const Api& api)
	{
		const std::wstring selfPath = CurrentImageLongPath();
		const std::wstring selfRegex = L"^" + EscapeRegex(selfPath) + L"$";

		// Create a suspended child of this test executable so its parent is deterministically this live process.
		SuspendedChild child;
		STARTUPINFOW si{};
		si.cb = sizeof(si);
		CHECK(CreateProcessW(selfPath.c_str(), nullptr, nullptr, nullptr, FALSE,
			CREATE_SUSPENDED | CREATE_NO_WINDOW, nullptr, nullptr, &si, &child.pi) != FALSE);
		if (!child.pi.hProcess)
			return;

		// Scenario 1: Multi-route parent inheritance + buffer boundaries.
		{
			RuleSetGuard rules{api, api.create()};
			CHECK(rules.set != nullptr);
			// 0: group 1 matches parent
			// 1: group 1 matches parent again (must be deduplicated)
			// 2: group 3 matches parent
			// 3: group 2 matches direct child
			CHECK(api.add(rules.set, selfRegex.c_str(), 1) == 1);
			CHECK(api.add(rules.set, L"nr_candidates_test\\.exe$", 1) == 1);
			CHECK(api.add(rules.set, L"nr_candidates_test", 3) == 1);
			CHECK(api.add(rules.set, L"direct_child\\.exe$", 2) == 1);

			int indices[4] = {-1, -1, -1, -1};
			std::vector<wchar_t> parentBuf(selfPath.size() + 16);

			// parents == 0 -> no inheritance.
			FillStale(parentBuf);
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 0,
				indices, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == 0);
			CHECK(parentBuf[0] == L'\0');

			// parents == 1 -> inherits [0, 2] and writes full parent path.
			FillStale(parentBuf);
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 1,
				indices, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == 2);
			CHECK(indices[0] == 0 && indices[1] == 2);
			CHECK(std::wstring(parentBuf.data()) == selfPath);

			// parentChars == selfPath.size() (1 wchar short for NUL) -> -1, must NOT misjudge or mutate indices!
			int untouched[4] = {123, 123, 123, 123};
			std::vector<wchar_t> shortBuf(selfPath.size(), L'X');
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 1,
				untouched, 4, shortBuf.data(), static_cast<int>(shortBuf.size())) == -1);
			CHECK(shortBuf[0] == L'\0');
			CHECK(untouched[0] == 123 && untouched[1] == 123);

			// parentChars == 1 -> -1, parentPath[0] == L'\0', indices untouched.
			wchar_t tinyBuf[2] = {L'Q', L'R'};
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 1,
				untouched, 4, tinyBuf, 1) == -1);
			CHECK(tinyBuf[0] == L'\0' && tinyBuf[1] == L'R');
			CHECK(untouched[0] == 123);

			// parentChars == selfPath.size() + 1 (exact fit including NUL) -> succeeds and leaves sentinel untouched.
			std::vector<wchar_t> exactBuf(selfPath.size() + 2, L'G');
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 1,
				indices, 4, exactBuf.data(), static_cast<int>(selfPath.size() + 1)) == 2);
			CHECK(indices[0] == 0 && indices[1] == 2);
			CHECK(std::wstring(exactBuf.data()) == selfPath);
			CHECK(exactBuf[selfPath.size()] == L'\0');
			CHECK(exactBuf[selfPath.size() + 1] == L'G');

			// Optional parentPath == nullptr, parentChars == 0 succeeds even on inherited match.
			int optIdx[4] = {0, 0, 0, 0};
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 1,
				optIdx, 4, nullptr, 0) == 2);
			CHECK(optIdx[0] == 0 && optIdx[1] == 2);

			// Direct child match takes priority over parent, leaves parentPath empty, succeeds even with parentChars == 1.
			wchar_t directTiny[2] = {L'M', L'N'};
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\direct_child.exe", 1,
				indices, 4, directTiny, 1) == 1);
			CHECK(indices[0] == 3);
			CHECK(directTiny[0] == L'\0' && directTiny[1] == L'N');

			// Unknown child path cannot inherit parent match -> -1.
			FillStale(parentBuf);
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"Unknown", 1,
				untouched, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == -1);
			CHECK(parentBuf[0] == L'\0');
			CHECK(untouched[0] == 123);

			// Non-process handle (Event) fails ReadLineage: direct match succeeds, non-match returns -1 (Pending).
			HandleGuard nonProcess{CreateEventW(nullptr, FALSE, FALSE, nullptr)};
			CHECK(nonProcess.handle != nullptr);
			CHECK(api.candidates(rules.set, nonProcess.handle, L"C:\\Synthetic\\direct_child.exe", 1,
				indices, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == 1);
			CHECK(indices[0] == 3 && parentBuf[0] == L'\0');

			FillStale(parentBuf);
			CHECK(api.candidates(rules.set, nonProcess.handle, L"C:\\Synthetic\\worker.exe", 1,
				untouched, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == -1);
			CHECK(parentBuf[0] == L'\0');
			CHECK(untouched[0] == 123);
		}

		// Scenario 2: Parent bypass vs direct child proxy, and parent bypass priority.
		{
			RuleSetGuard rules{api, api.create()};
			CHECK(rules.set != nullptr);
			// 0: group 1 matches parent
			// 1: group 0 (bypass) matches parent (added after group 1!)
			// 2: group 2 matches direct child
			CHECK(api.add(rules.set, selfRegex.c_str(), 1) == 1);
			CHECK(api.add(rules.set, L"nr_candidates_test\\.exe$", 0) == 1);
			CHECK(api.add(rules.set, L"direct_game\\.exe$", 2) == 1);

			int indices[4] = {-1, -1, -1, -1};
			std::vector<wchar_t> parentBuf(selfPath.size() + 16);

			// Unmatched child inherits parent's bypass (index 1 only, not 0) and writes parentPath.
			FillStale(parentBuf);
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\worker.exe", 1,
				indices, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == 1);
			CHECK(indices[0] == 1);
			CHECK(std::wstring(parentBuf.data()) == selfPath);

			// Direct child proxy beats parent bypass, parentPath stays empty.
			FillStale(parentBuf);
			CHECK(api.candidates(rules.set, child.pi.hProcess, L"C:\\Synthetic\\direct_game.exe", 1,
				indices, 4, parentBuf.data(), static_cast<int>(parentBuf.size())) == 1);
			CHECK(indices[0] == 2);
			CHECK(parentBuf[0] == L'\0');
		}

		// Scenario 3: Existing nr_match / nr_running API & ABI regression.
		{
			RuleSetGuard rules{api, api.create()};
			CHECK(rules.set != nullptr);
			CHECK(api.add(rules.set, L"bypass\\.exe$", 0) == 1);
			CHECK(api.add(rules.set, L"proxy_one\\.exe$", 1) == 1);
			CHECK(api.add(rules.set, selfRegex.c_str(), 2) == 1);

			CHECK(api.match(rules.set, nullptr, L"C:\\bypass.exe", 0) == 0);
			CHECK(api.match(rules.set, nullptr, L"C:\\proxy_one.exe", 0) == 1);
			CHECK(api.match(rules.set, nullptr, L"C:\\other.exe", 0) == 0);
			CHECK(api.match(rules.set, nullptr, L"Unknown", 0) == -1);
			CHECK(api.match(rules.set, child.pi.hProcess, L"C:\\worker.exe", 1) == 2);

			// nr_running: suspended child is a different PID with matching parent (self), so parents=1 finds it;
			// impossible rule returns 0; null rules returns -1.
			CHECK(api.running(nullptr, 0) == -1);
			CHECK(api.running(rules.set, 1) == static_cast<int>(child.pi.dwProcessId));

			RuleSetGuard impossible{api, api.create()};
			CHECK(api.add(impossible.set, L"__never_matches_any_windows_binary_9f8e7d6c__", 1) == 1);
			CHECK(api.running(impossible.set, 0) == 0);
		}
	}

	void TestProcessRulesLineageInvariants()
	{
		// Verify shared ProcessRules.h anti-PID-reuse, exited-parent, unknown, and depth invariants.
		ProcessInfo child{L"C:\\Games\\worker.exe", 20, 200, true, false};
		ProcessInfo parent{L"C:\\Games\\launcher.exe", 0, 100, true, false};
		auto matchLauncher = [](const std::wstring& p, bool) {
			return ProcessRules::Matches(p, ProcessRules::Compile(L"launcher\\.exe$"));
		};

		// Valid lineage -> Matched.
		CHECK(ProcessRules::Classify(child, true, [&](DWORD) { return parent; }, matchLauncher) == ProcessRules::Result::Matched);

		// Recycled PID (parent.createTime > child.createTime) -> Unmatched.
		parent.createTime = 250;
		CHECK(ProcessRules::Classify(child, true, [&](DWORD) { return parent; }, matchLauncher) == ProcessRules::Result::Unmatched);

		// Exited parent -> Unmatched.
		parent.createTime = 100;
		parent.exited = true;
		CHECK(ProcessRules::Classify(child, true, [&](DWORD) { return parent; }, matchLauncher) == ProcessRules::Result::Unmatched);

		// Missing creation time on matched parent -> Pending (must not confirm inheritance).
		parent.exited = false;
		parent.createTime = 0;
		CHECK(ProcessRules::Classify(child, true, [&](DWORD) { return parent; }, matchLauncher) == ProcessRules::Result::Pending);

		// Unreadable live parent ("Unknown") -> Pending.
		parent.createTime = 100;
		parent.name = L"Unknown";
		CHECK(ProcessRules::Classify(child, true, [&](DWORD) { return parent; }, matchLauncher) == ProcessRules::Result::Pending);
	}
}

int wmain(int argc, wchar_t** argv)
{
	if (argc < 2)
	{
		std::fwprintf(stderr, L"Usage: %ls <path-to-RouteHelper.bin>\n", argv[0]);
		return 2;
	}

	Api api;
	api.module = LoadLibraryW(argv[1]);
	CHECK(api.module != nullptr);
	if (!api.module)
		return 1;

	api.create = reinterpret_cast<NrCreateFn>(GetProcAddress(api.module, "nr_create"));
	api.free = reinterpret_cast<NrFreeFn>(GetProcAddress(api.module, "nr_free"));
	api.add = reinterpret_cast<NrAddFn>(GetProcAddress(api.module, "nr_add"));
	api.match = reinterpret_cast<NrMatchFn>(GetProcAddress(api.module, "nr_match"));
	api.running = reinterpret_cast<NrRunningFn>(GetProcAddress(api.module, "nr_running"));
	api.candidates = reinterpret_cast<NrCandidatesFn>(GetProcAddress(api.module, "nr_candidates"));

	CHECK(api.create != nullptr);
	CHECK(api.free != nullptr);
	CHECK(api.add != nullptr);
	CHECK(api.match != nullptr);
	CHECK(api.running != nullptr);
	CHECK(api.candidates != nullptr);

	if (g_failures == 0)
	{
		TestInvalidArgumentsAndStaleReset(api);
		TestMatchingOrderBypassAndCapacity(api);
		TestParentInheritanceAndBuffers(api);
		TestProcessRulesLineageInvariants();
	}

	if (g_failures != 0)
	{
		std::fprintf(stderr, "RouteHelper ProcessRules native tests FAILED (%d failures).\n", g_failures);
		return 1;
	}

	std::printf("RouteHelper ProcessRules native tests PASSED.\n");
	return 0;
}
'@

try {
    [IO.File]::WriteAllText($testSrc, $cppSource, [Text.UTF8Encoding]::new($false))

    $devShell = Find-VsDevShell
    & $devShell -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null

    Write-Host "Building RouteHelper ($Configuration|x64) into isolated output: $outDir"
    & msbuild $projectPath /nologo /v:minimal /t:Build `
        "/p:Configuration=$Configuration" `
        '/p:Platform=x64' `
        "/p:OutDir=$outDir" `
        "/p:IntDir=$intDir"
    if ($LASTEXITCODE -ne 0) {
        throw "MSBuild failed with exit code $LASTEXITCODE."
    }

    $dllPath = Join-Path $outDir 'RouteHelper.bin'
    if (-not (Test-Path -LiteralPath $dllPath)) {
        throw "Expected isolated build output not found: $dllPath"
    }

    $exports = & dumpbin /nologo /exports $dllPath
    if ($LASTEXITCODE -ne 0) {
        throw "dumpbin failed with exit code $LASTEXITCODE."
    }
    $exportsText = $exports -join "`n"
    foreach ($sym in 'nr_create', 'nr_free', 'nr_add', 'nr_match', 'nr_running', 'nr_candidates') {
        if ($exportsText -notmatch "\b$([regex]::Escape($sym))\b") {
            throw "Missing expected export in RouteHelper.bin: $sym"
        }
    }
    Write-Host 'Verified C exports: nr_create, nr_free, nr_add, nr_match, nr_running, nr_candidates'

    Write-Host 'Compiling native C++ test harness...'
    & cl.exe /nologo /EHsc /W4 /WX /std:c++20 /DUNICODE /D_UNICODE `
        "/I$redirectorDir" `
        "/Fo$testObj" `
        "/Fe$testExe" `
        $testSrc
    if ($LASTEXITCODE -ne 0) {
        throw "cl.exe failed with exit code $LASTEXITCODE."
    }

    Write-Host 'Running native tests...'
    & $testExe $dllPath
    if ($LASTEXITCODE -ne 0) {
        throw "Native test executable failed with exit code $LASTEXITCODE."
    }
}
finally {
    if (-not $KeepTemp -and (Test-Path -LiteralPath $tempRoot)) {
        $full = [IO.Path]::GetFullPath($tempRoot)
        if ([IO.Path]::GetDirectoryName($full) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
            [IO.Path]::GetFileName($full) -match '^netch-routehelper-test-[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $full -Recurse -Force
        }
    }
}
