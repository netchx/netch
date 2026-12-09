param (
    [string] $Core
)

$ErrorActionPreference = 'Stop'
$cores = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'cores.psd1')

try {
    if ($Core) {
        if (-not $cores.ContainsKey($Core)) {
            throw "Unknown core '$Core'. Available cores: $($cores.Keys -join ', ')"
        }
        $names = @($Core)
    }
    else {
        & (Join-Path $PSScriptRoot 'clean.ps1')
        $names = $cores.Keys | Sort-Object
    }

    $destination = Join-Path $PSScriptRoot 'release'
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($name in $names) {
        $spec = $cores[$name]
        Write-Host "Downloading $name"
        $archive = New-TemporaryFile
        try {
            Invoke-WebRequest -Uri $spec.Url -OutFile $archive.FullName
            if ($spec.ArchiveSha256 -and (Get-FileHash $archive.FullName -Algorithm SHA256).Hash -ne $spec.ArchiveSha256) {
                throw "$name archive SHA-256 mismatch"
            }

            $zip = [System.IO.Compression.ZipFile]::OpenRead($archive.FullName)
            try {
                $entry = $zip.GetEntry($spec.Entry)
                if ($null -eq $entry) {
                    throw "$($spec.Entry) is missing from the official archive"
                }
                $binary = Join-Path $destination $spec.File
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $binary, $true)
                $hash = (Get-FileHash $binary -Algorithm SHA256).Hash.ToLowerInvariant()
                if ($spec.BinarySha256 -and $hash -ne $spec.BinarySha256) {
                    Remove-Item -LiteralPath $binary -Force
                    throw "$name binary SHA-256 mismatch"
                }
                Write-Host "$hash $($spec.File)"
            }
            finally {
                $zip.Dispose()
            }
        }
        finally {
            Remove-Item -LiteralPath $archive.FullName -ErrorAction SilentlyContinue
        }
    }
}
catch {
    Write-Host "Core download failed: $_" -ForegroundColor Red
    exit 1
}
exit 0
