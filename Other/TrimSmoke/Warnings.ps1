param(
    [Parameter(Mandatory)][string]$LogPath,
    [string]$BaselinePath = "$PSScriptRoot\warnings.txt"
)

$ErrorActionPreference = 'Stop'
# Compare by diagnostic and call site, not by machine-specific source paths or line numbers.
$expected = [Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
foreach ($row in Get-Content -LiteralPath $BaselinePath -Encoding UTF8) {
    $count, $site = $row -split ' ', 2
    $expected.Add($site, [int]$count)
}

# A generic constraint names its target with "in", not "call to". Keep it distinct even when
# several targets trigger the same warning code in one method.
$targetPattern = "(?:Using member|[Cc]all to|^Method|^Interface member|^P/invoke method|of method| in|overridden generic parameter '[^']+' of) '([^']+\.[^']+)'"
$checked = 0
$unexpected = foreach ($line in Get-Content -LiteralPath $LogPath -Encoding UTF8) {
    if ($line -notmatch '\bwarning IL\d+:') { continue }
    if ($line -notmatch '\bwarning (IL\d+): (.+?): (.+)$') {
        # A compiler warning or grouped IL2104 should never disappear due to an unrecognized format.
        $line
        continue
    }
    $site = "$($Matches[1]) $($Matches[2])"
    $details = $Matches[3]
    if ($site -match '^IL\d+ Netch\.' -or $details -notmatch $targetPattern) {
        $line
        continue
    }
    $site += " -> $($Matches[1])"
    if (!$expected.ContainsKey($site) -or $expected[$site] -eq 0) {
        $line
        continue
    }
    $expected[$site]--
    $checked++
}
if ($unexpected) {
    throw "Unreviewed trim warnings. Check the call sites before changing the baseline.$([Environment]::NewLine)$($unexpected -join [Environment]::NewLine)"
}
if (!$checked -and $expected.Count) {
    throw 'No trim diagnostics found. Run a clean self-contained publish with TrimmerSingleWarn=false.'
}
Write-Host "Checked $checked known runtime and library trim warnings."
