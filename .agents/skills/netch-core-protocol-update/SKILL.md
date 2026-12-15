---
name: netch-core-protocol-update
description: >-
  Use this skill when updating Netch's bundled proxy/auxiliary cores (mihomo,
  sing-box with libcronet.dll, xray, tun2socks, pcap2socks, wintun), maintaining
  the built-in AioDNS service, updating or adding proxy protocol parameters
  across URI/Clash parsers, validators, core config generators, WinUI node
  editor and shared editor helpers, i18n, and unit tests, or packaging releases.
---

# Netch Core, Protocol, Parser & WinUI Update Runbook

Keep this repo synchronized across **core binaries**, **Netch.Core** (models, validators, URI/Clash parsers, core routing & config builders, `ServerEditorHelper`, `zh-CN` i18n), **WinUI** (`Netch.App`), and **Tests**.

Refer to [references/protocol-matrix.md](./references/protocol-matrix.md) for the complete 15-protocol file map, `CoreSelector` routing table, and new-protocol creation checklist.

---

## 1. Updating Bundled Cores

| Component | Output Location | Build / Update Source | SHA-256 Check | In-App Updater (`Netch.App`) |
| --- | --- | --- | --- | --- |
| `mihomo` | `Other/release/mihomo.exe` -> `bin/` | [Other/cores.psd1](../../../Other/cores.psd1) | `Other/cores.psd1` | `Downloads.Cores` (`Mihomo`) |
| `sing-box` + `libcronet.dll` | `Storage/sing_box/` (tests) → `bin/sing_box/` on demand | Replace from `SagerNet/sing-box` Windows amd64 zip | — | `Downloads.Cores` (`sing-box`) + `CoreFiles` |
| `xray` | `Other/release/xray.exe` (tests) → `bin/` on demand | [Other/cores.psd1](../../../Other/cores.psd1) | `Other/cores.psd1` | `Downloads.Cores` (`Xray-core`) |
| `tun2socks` | `Other/release/tun2socks-windows-amd64.exe` -> `bin/` | [Other/cores.psd1](../../../Other/cores.psd1) | `Other/cores.psd1` | `Downloads.Cores` (`tun2socks`) |
| `pcap2socks` | `Other/release/pcap2socks.exe` -> `bin/` | [Other/cores.psd1](../../../Other/cores.psd1) | `Other/cores.psd1` | `Downloads.Cores` (`pcap2socks`) |
| `wintun` | `Other/release/wintun.dll` -> `bin/` | [Other/cores.psd1](../../../Other/cores.psd1) | `Other/cores.psd1` | `Downloads.Cores` (`WinTUN`) |

### Procedure

Xray and sing-box are optional downloads. The default portable packages exclude both. Keep the test copies below for offline schema checks. For a new first-install version update the matching version and upstream ZIP SHA-256 in [OptionalCore.cs](../../../Netch.Core/Services/OptionalCore.cs). Use stable releases only, including for optional cores. Verify both sing-box files install together. Enable MASQUE only on a compatible stable release.

1. **Bundled core downloads (`xray`, `tun2socks`, `pcap2socks`, `wintun`, `mihomo`)**:
   - Update the release URL, ZIP entry if needed, and existing archive/binary SHA-256 checks in [Other/cores.psd1](../../../Other/cores.psd1).
   - Run `& .\Other\build.ps1 -Core <name>` to refresh one core in `Other/release/`, or run without `-Core` to refresh all five.
   - The root [build.ps1](../../../build.ps1) reads the same manifest to validate cached binaries. CI caches `Other/release/` keyed by the build scripts and core manifest via `hashFiles`.
2. **`sing-box` + Naive `libcronet.dll`**:
   - Replace `sing-box.exe`, `libcronet.dll`, and `LICENSE` together in `Storage/sing_box/` from the same official release archive. Never ship `sing-box.exe` without sibling `libcronet.dll`.
   - Verify `Netch.App/Services/Downloads.cs` (`Cores` asset filename pattern, version CLI argument, and `CoreFiles` copying sibling `libcronet.dll`).
   - Check version-specific error hints or guards in [SingboxController.cs](../../../Netch.Core/Servers/Singbox/SingboxController.cs) (e.g., cert pin or MASQUE support messages).
3. **Upstream schema & metadata audit**:
   - Inspect upstream release notes for new/renamed/deprecated protocol fields, TLS options, or CLI flags (`Guard` args / `StartedKeywords` / `FailedKeywords`).
   - Update [Storage/README.md](../../../Storage/README.md) (packaged as `licenses/Components.md`) if component notes change.
   - Run offline config checks (`mihomo.exe -t`, `sing-box.exe check`, `xray.exe run -test`) and `dotnet test Tests/Tests.csproj -p:Platform=x64`.

### Built-in AioDNS

- The C# service is in [AioDnsServer.cs](../../../Netch.Core/Services/AioDnsServer.cs) and starts through [DNSController.cs](../../../Netch.Core/Controllers/DNSController.cs).
- The build copies [Storage/aiodns.conf](../../../Storage/aiodns.conf) to `bin/aiodns.conf`. Use [AioDnsTests.cs](../../../Tests/AioDnsTests.cs) to verify resolver and routing changes.

---

## 2. Updating Protocol Parameters (End-to-End Checklist)

Follow this order whenever adding or changing a protocol field so import, export, routing, validation, and WinUI stay aligned:

1. **Model & Constants**:
   - Add or update properties on `Server` / `ProtocolExtraItem` in [Server.cs](../../../Netch.Core/Models/Server.cs) or the protocol subclass in `Netch.Core/Servers/<Proto>/`.
   - Add option lists (ciphers, modes, congestion controls) to [Constants.cs](../../../Netch.Core/Constants.cs).
   - **Never renumber** existing members in [EConfigType.cs](../../../Netch.Core/Enums/EConfigType.cs); only append at the end to preserve user `settings.json`.
2. **Validation & Normalization**:
   - Add field rules to `ServerValidator.Validate` in [ServerValidator.cs](../../../Netch.Core/Utils/ServerValidator.cs) so `ServerEditorHelper`, `NodeEditor`, and parsers share the exact same checks.
   - Re-use those helpers in each protocol's `CheckServer(Server)` method.
   - Put editor defaults, save-time field cleanup/normalization, and `ValidateForSave` in [ServerEditorHelper.cs](../../../Netch.Core/Utils/ServerEditorHelper.cs).
3. **URI Import & Export**:
   - Shared TLS / transport / query helpers live in [ServerUtilBase.cs](../../../Netch.Core/Services/ServerUtilBase.cs) and [SingboxUtilBase.cs](../../../Netch.Core/Servers/Singbox/SingboxUtilBase.cs).
   - Update `ParseUri` and `GetShareLink` in `Netch.Core/Servers/<Proto>/*Util.cs` (and [VmessQRCode.cs](../../../Netch.Core/Servers/V2ray/ShareModels/VmessQRCode.cs) for VMess JSON).
   - Check [ShareLink.cs](../../../Netch.Core/Utils/ShareLink.cs) and [ServerHelper.cs](../../../Netch.Core/Utils/ServerHelper.cs) if scheme handling or display names change.
4. **Clash YAML Import**:
   - Map all official Clash/Mihomo aliases and option types in [ClashProxyList.cs](../../../Netch.Core/Utils/ClashProxyList.cs).
   - Explicitly consume fields (`Take`/`Flag`/`Number`/`Text`) — `Fields.EnsureEmpty()` rejects unknown keys intentionally so unsupported options are skipped cleanly rather than silently dropped.
5. **Core Selection & Config Generation**:
   - Update routing predicates (`UsesXhttp`, `CanUseMihomoXhttp`, `UsesSingbox`) in [CoreSelector.cs](../../../Netch.Core/Servers/V2ray/CoreSelector.cs) if a parameter determines which core runs the node.
   - Wire the parameter into [MihomoConfig.cs](../../../Netch.Core/Servers/Mihomo/MihomoConfig.cs), [SingboxController.cs](../../../Netch.Core/Servers/Singbox/SingboxController.cs), and/or [V2rayConfigUtils.cs](../../../Netch.Core/Servers/V2ray/V2rayConfigUtils.cs). Throw `MessageException` with a translated message when a core cannot support a parameter combination instead of silently ignoring it.
6. **WinUI Editor (`Netch.App`)**:
   - Wire the control, visibility condition, and `ServerEditorHelper` integration in [NodeEditor.cs](../../../Netch.App/Dialogs/NodeEditor.cs).
   - Keep clipboard/file import and subscription entrypoints in sync in [NodesPage.xaml.cs](../../../Netch.App/Pages/NodesPage.xaml.cs).
7. **Localization & Unit Tests**:
   - Add every new label and validation string to [Netch.Core/Resources/i18n/zh-CN](../../../Netch.Core/Resources/i18n/zh-CN) and update the other built-in dictionaries in that directory as needed.
   - Add round-trip, negative-input, Clash YAML, `ServerValidator`, `CoreSelector`, core config, `ServerEditorHelper` (`Tests/NodeEditors.cs`), and `zh-CN` coverage in `Tests/`.

---

## 3. Verification & Packaging Gate

Run tests and the WinUI build after every change:

```pwsh
dotnet test Tests/Tests.csproj -p:Platform=x64 --nologo
dotnet build Netch.App/Netch.App.csproj -p:Platform=x64 --nologo -v:minimal
```

Validate [Netch.Core/Resources/i18n/zh-CN](../../../Netch.Core/Resources/i18n/zh-CN) with case-sensitive JSON (never PowerShell `ConvertFrom-Json`, because `zh-CN` has legacy case-variant keys like `OBFS` / `Obfs`):

```pwsh
[System.Text.Json.JsonDocument]::Parse((Get-Content Netch.Core\Resources\i18n\zh-CN -Raw -Encoding UTF8)) | Out-Null
```

When preparing portable packages (see repo root `AGENTS.md` and [.github/workflows/release.yml](../../../.github/workflows/release.yml)):

- **WinUI self-contained single-file package (default)**: `./build.ps1 -Configuration Release -OutputPath release` (or `-SelfContained $true`) -> verify root `Netch.App.exe`, bundled `bin/mihomo.exe`, `bin/`, `mode/`, `logging/`, `data/`, and `licenses/` (`LICENSE`, `NOTICE.txt`, `Components.md`).
- **WinUI framework-dependent single-file package (requires system `.NET 10 Runtime (x64)`)**: `./build.ps1 -Configuration Release -OutputPath release-framework-dependent -SelfContained $false` -> verify the same single-file directory layout with only `Netch.App.exe` at the root.

---

## 4. Repo-Specific Pitfalls & Invariants

- **Strict analyzers on `Netch.Core`**: `CodeAnalysisTreatWarningsAsErrors=true` and `Nullable.Extended.Analyzer` (`NX0001`–`NX0003`) are enabled. Never use the null-forgiving operator (`!`) in `Netch.Core`.
- **Single URL-decode**: `Utils.ParseQueryString` already splits with `Split('=', 2)` and decodes keys/values once; never call `UrlDecode` again on values returned by `ParseQueryString`.
- **HTTP `Netch://` export invariant**: `HttpUtil.GetShareLink` intentionally returns `string.Empty` so `ShareLink.GetShareLink` falls back to `Netch://` (`Tests/Scenes.cs`).
- **Clash SS UDP-over-TCP**: `udp-over-tcp: true` without `udp-over-tcp-version: 2` must skip the node (`Tests/ClashImport.cs`).
- **WinUI `ComboBox` selection vs clearing**: Ensure empty-by-default fields allow resetting, while non-empty defaults (`"auto"`, `"none"`, `"bbr"`) stay selected when creating new nodes (`NodeEditor.Options`).
- **Test assembly boundary**: `Tests.csproj` references `Netch.Core.csproj`, not `Netch.App.csproj`. Keep shared validation, parsing, and `ServerEditorHelper` normalization/defaults in `Netch.Core` so tests exercise the same code used by WinUI.
