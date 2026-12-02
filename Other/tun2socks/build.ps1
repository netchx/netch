Push-Location (Split-Path $MyInvocation.MyCommand.Path -Parent)
$ErrorActionPreference = 'Stop'

$version = 'v2.7.0'
$archive = Join-Path $PWD 'tun2socks-windows-amd64.zip'
$expectedSha256 = 'c5d46e9452f6c9cc7c15ab9158d6d6a0169ceecd6bca019ce476b49337d2be43'
$expectedBinarySha256 = '076b3c3d6a372bae3f49f2b415a4105f70c30a3ed3caaed7979390e649892559'

try {
    Invoke-WebRequest -Uri "https://github.com/xjasonlyu/tun2socks/releases/download/$version/tun2socks-windows-amd64.zip" -OutFile $archive
    if ((Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedSha256) {
        throw 'tun2socks archive SHA-256 mismatch'
    }

    $destination = Join-Path (Split-Path $PWD -Parent) 'release'
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
    try {
        $entry = $zip.GetEntry('tun2socks-windows-amd64.exe')
        if ($null -eq $entry) { throw 'tun2socks-windows-amd64.exe is missing from the official archive' }
        $binary = Join-Path $destination 'tun2socks-windows-amd64.exe'
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $binary, $true)
        if ((Get-FileHash $binary -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedBinarySha256) {
            Remove-Item $binary -ErrorAction SilentlyContinue
            throw 'tun2socks executable SHA-256 mismatch'
        }
    }
    finally { $zip.Dispose() }
}
finally {
    Remove-Item $archive -ErrorAction SilentlyContinue
    Pop-Location
}
exit 0
