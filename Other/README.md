# Bundled cores

`cores.psd1` defines the upstream archive, ZIP entry, output filename and existing SHA-256 checks for each downloaded core.

```powershell
./Other/build.ps1
./Other/build.ps1 -Core xray
```

The first command refreshes all five cores in `Other/release/`; the second refreshes one core without changing the other binaries.

- Mihomo uses the Windows amd64-v1 release.
- tun2socks uses the Windows amd64 release (GOAMD64=v1).
- Xray-core is downloaded on demand for advanced XHTTP. The local copy is used for offline tests only.
