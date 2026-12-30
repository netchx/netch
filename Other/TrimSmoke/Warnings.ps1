param([Parameter(Mandatory)][string]$LogPath)

$ErrorActionPreference = 'Stop'
# Compare by diagnostic and call site, not by machine-specific source paths or line numbers.
$expected = [Collections.Generic.Dictionary[string,int]]::new([StringComparer]::Ordinal)
foreach ($row in Get-Content -LiteralPath "$PSScriptRoot\warnings.txt" -Encoding UTF8) {
    $count, $site = $row -split ' ', 2
    $expected.Add($site, [int]$count)
}

$checked = 0
$unexpected = foreach ($line in Get-Content -LiteralPath $LogPath -Encoding UTF8) {
    if ($line -notmatch '\bwarning IL\d+:') { continue }
    if ($line -notmatch '\bwarning (IL\d+): (.+?): (.+)$') {
        # A compiler warning or grouped IL2104 should never disappear due to an unrecognized format.
        $line
        continue
    }
    $site = "$($Matches[1]) $($Matches[2])"
    if ($Matches[3] -match "(?:Using member|[Cc]all to|^Method) '([^']+)'") {
        $site += " -> $($Matches[1])"
    }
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
