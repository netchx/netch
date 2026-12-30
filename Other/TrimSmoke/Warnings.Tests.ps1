$ErrorActionPreference = 'Stop'
$baseline = [IO.Path]::GetTempFileName()
$log = [IO.Path]::GetTempFileName()

try {
    $site = 'IL2071 Example.Factory.Resolve(Type) -> Example.Factory.Make<T>()'
    $known = "ILLink : Trim analysis warning IL2071: Example.Factory.Resolve(Type): 'T' generic argument does not satisfy 'DynamicallyAccessedMemberTypes.PublicConstructors' in 'Example.Factory.Make<T>()'."
    @("1 $site", "1 $($site.Replace('Example.', 'Netch.'))") | Set-Content -LiteralPath $baseline -Encoding UTF8
    $known | Set-Content -LiteralPath $log -Encoding UTF8
    & "$PSScriptRoot\Warnings.ps1" -LogPath $log -BaselinePath $baseline

    $cases = @{
        ChangedTarget = $known.Replace('Make<T>', 'Create<T>')
        IncreasedCount = @($known, $known)
        ProjectWarning = $known.Replace('Example.', 'Netch.')
        GroupedWarning = "Library.dll : warning IL2104: Assembly 'Library' produced trim warnings."
        MissingLogOutput = 'Build skipped'
    }
    foreach ($case in $cases.GetEnumerator()) {
        $case.Value | Set-Content -LiteralPath $log -Encoding UTF8
        try {
            & "$PSScriptRoot\Warnings.ps1" -LogPath $log -BaselinePath $baseline
        } catch {
            if ($_.Exception.Message -notmatch '^(Unreviewed trim warnings|No trim diagnostics)') { throw }
            continue
        }
        throw "Trim warning check missed $($case.Key)."
    }
    Write-Host 'Trim warning checks passed.'
} finally {
    Remove-Item -LiteralPath $baseline, $log -Force
}
