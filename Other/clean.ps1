$release = Join-Path $PSScriptRoot 'release'
if (Test-Path -LiteralPath $release) {
    Remove-Item -LiteralPath $release -Recurse -Force
}
exit 0
