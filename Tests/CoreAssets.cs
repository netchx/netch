using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.Models;
using Netch.Models.GitHubRelease;
using Netch.Models.Modes.ProcessMode;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public class CoreAssets
{
    private sealed class TestGuard(string file) : Guard(file)
    {
        public override string Name => "test";
        public void Change(string file) => ChangeMainFile(file);
    }

    [TestMethod]
    public void GuardValidatesTheReplacementBeforeReleasingTheOriginalProcess()
    {
        var executable = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var guard = new TestGuard(executable);
        using var original = guard.Instance;
        Assert.ThrowsExactly<MessageException>(() => guard.Change(Guid.NewGuid().ToString("N")));
        Assert.AreSame(original, guard.Instance);
        Assert.AreEqual(executable, guard.ExecutablePath);

        var replacement = Path.Combine(Environment.SystemDirectory, "ping.exe");
        guard.Change(replacement);
        using var changed = guard.Instance;
        Assert.AreNotSame(original, changed);
        Assert.AreEqual(replacement, guard.ExecutablePath);
    }

    [TestMethod]
    public void JsonSerializationPreservesLegacyPresetsAndExplicitOptions()
    {
        var data = new { Text = "中文", Missing = (string)null };
        var legacy = JsonUtils.Serialize(data);
        StringAssert.Contains(legacy, "\n");
        StringAssert.Contains(legacy, "中文");
        Assert.IsFalse(legacy.Contains("Missing"));
        Assert.AreEqual(legacy, JsonUtils.Serialize(data, indented: false));
        Assert.AreEqual(legacy, JsonUtils.Serialize(data, options: null));
        StringAssert.Contains(JsonUtils.Serialize(data, nullValue: true), "\"Missing\": null");
        var compact = JsonUtils.Serialize(data, new System.Text.Json.JsonSerializerOptions());
        Assert.IsFalse(compact.Contains('\n'));
        Assert.AreEqual("", JsonUtils.Serialize(null));
        Assert.AreEqual("", JsonUtils.Serialize(typeof(string)));
    }

    [TestMethod]
    public void EmbeddedAssetsLoadFromCore()
    {
        var zh = EmbedUtils.GetEmbedBytes("Netch.Resources.zh-CN");
        Assert.IsTrue(zh.Length > 0);

        Assert.IsFalse(string.IsNullOrEmpty(EmbedUtils.GetEmbedText(Netch.Constants.V2raySampleHttpRequestFileName)));
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("zh-CN", "已导入 3 个节点。")]
    [DataRow("zh-TW", "已匯入 3 個節點。")]
    [DataRow("zh-HK", "已匯入 3 個節點。")]
    [DataRow("ja-JP", "3 個のノードをインポートしました。")]
    [DataRow("ar", "تم استيراد 3 عقدة.")]
    [DataRow("ru", "Импортировано узлов: 3.")]
    [DataRow("fa-IR", "3 گره وارد شد.")]
    public void FormatsEmbeddedTranslations(string language, string expected)
    {
        try
        {
            CollectionAssert.Contains(i18N.GetTranslateList(), "ja-JP");
            i18N.Load(language);
            Assert.AreEqual(expected, i18N.TranslateFormat("Imported {0} nodes.", 3));
        }
        finally
        {
            i18N.Load("en-US");
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void SystemLanguageUsesUiCultureAndModesHaveFallbackNames()
    {
        var current = CultureInfo.CurrentCulture;
        var currentUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-TW");
            i18N.Load("System");
            Assert.AreEqual("zh-TW", i18N.LangCode);

            var mode = new Redirector { FullName = "Custom.json", Remark = { ["zh-CN"] = "自定义规则" } };
            Assert.AreEqual("Custom", mode.i18NRemark);
            mode.Remark["en"] = "Custom rules";
            Assert.AreEqual("Custom rules", mode.i18NRemark);
        }
        finally
        {
            CultureInfo.CurrentCulture = current;
            CultureInfo.CurrentUICulture = currentUi;
            i18N.Load("en-US");
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void RegionalOverrideKeepsEmbeddedTranslationsAndIgnoresInvalidFormat()
    {
        var originalDirectory = Directory.GetCurrentDirectory();
        var temp = Directory.CreateTempSubdirectory("netch-test-locale-");
        try
        {
            Directory.SetCurrentDirectory(temp.FullName);
            Directory.CreateDirectory("i18n");
            File.WriteAllText(Path.Combine("i18n", "zh-HK"), """
                {"Settings":"自訂設定","Imported {0} nodes.":"已匯入 {1} 個節點。"}
                """);

            i18N.Load("zh-HK");
            Assert.AreEqual("zh-HK", i18N.LangCode);
            Assert.AreEqual("自訂設定", i18N.Translate("Settings"));
            Assert.AreEqual("已匯入 3 個節點。", i18N.TranslateFormat("Imported {0} nodes.", 3));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            i18N.Load("en-US");
            temp.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void ChineseTranslationCoversAllValidatorMessagesAndProtocolLabels()
    {
        var keys = new[]
        {
            "Enter an address and a valid port.",
            "Enter both a SOCKS username and password, or leave both empty.",
            "HTTP headers must use 'Name: Value' format.",
            "HTTP method",
            "Additional HTTP paths",
            "gRPC User-Agent",
            "Check the required protocol fields.",
            "Invalid VLESS encryption setting.",
            "Check the Shadowsocks encryption method and password.",
            "Enter valid Base64 WireGuard keys.",
            "The WireGuard local interface address is invalid.",
            "WireGuard reserved must contain three values between 0 and 255.",
            "Enter an obfuscation password.",
            "Gecko packet sizes must be positive integers.",
            "Gecko min packet size cannot exceed max packet size.",
            "Port hopping range is invalid.",
            "Hop interval must be at least 5 seconds.",
            "Enter a valid TUIC UUID and password.",
            "URI template must start with '/'.",
            "Invalid PEM certificate.",
            "CA certificate (PEM, optional)",
            "Enter a Reality public key.",
            "Short ID must be an even-length hex string up to 16 characters.",
            "Choose a transport that supports REALITY or change the TLS security mode.",
            "XHTTP extra must be a valid JSON object.",
            "Legacy flow",
            "Gecko min packet size",
            "Gecko max packet size",
            "Idle check interval (s)",
            "Idle session timeout (s)",
            "Min idle sessions",
            "QUIC congestion control",
            "UDP relay mode",
            "Reduce RTT",
            "Disable SNI",
            "Enter a port between 1 and 65535.",
            "Import Servers From File…",
            "Start automatically at launch",
            "Connect the startup or last used scene",
            "Minimize to tray when started",
            "Update subscriptions at launch",
            "Update (direct)",
            "Update via proxy",
            "Update subscriptions",
            "Update all (direct)",
            "Update all via proxy",
            "Select proxy node",
            "Select a node to use as a temporary proxy for updating subscriptions.",
            "No nodes available to use as proxy.",
            "The session is busy. Try again when it is ready.",
            "The temporary proxy could not start.",
            "Enter a valid group name.",
            "A group with this name already exists.",
            "AWG version",
            "Header protection key",
            "Health check",
            "Port range",
            "Multiplexing",
            "Handshake mode",
            "Traffic pattern",
            "QUIC versions",
            "TrustTunnel does not support REALITY.",
            "Max connections and max streams cannot both be set.",
            "Mieru transport must be TCP or UDP.",
            "Profile name",
            "Incomplete subscription response.",
            "Mieru MTU must be between 1280 and 1500.",
            "Invalid Mieru traffic pattern.",
            "The bundled Mihomo core does not support this ShadowsocksR cipher, protocol or obfuscation.",
            "Gecko packet sizes must not exceed 2048 bytes.",
            "Xray requires encryption for this server.",
            "Mieru port range must be a single start-end range.",
            "Mieru traffic pattern must be valid Base64.",
            "ShadowQUIC versions must be v1 or v2.",
            "AmneziaWG supports at most one IPv4 and one IPv6 local address.",
            "AmneziaWG Jmin cannot exceed Jmax.",
            "AmneziaWG H1-H4 must be unsigned integers or min-max ranges.",
            "Self-contained",
            "Framework-dependent",
            "External CLI",
            "CLI executable",
            "CLI arguments",
            "Local SOCKS5 port",
            "Enter the CLI executable path.",
            "External CLI executable not found: {0}",
            "External CLI exited with code {0}. See logging\\external-cli.log.",
            "External CLI did not open SOCKS5 port {0} in time. See logging\\external-cli.log.",
            "External CLI nodes cannot be shared as links.",
            "External CLI nodes cannot be imported from share links.",
            "Protocol custom cores",
            "Add protocol custom core",
            "Edit protocol custom core",
            "Bind custom CLI or modified core binary per protocol",
            "Reuse Mihomo config",
            "Reuse sing-box config",
            "Reuse Xray config",
            "Launch mode",
            "Arguments template",
            "Fill preset",
            "Set as default core for this protocol",
            "Enter a custom core name.",
            "Choose a protocol for the custom core.",
            "Choose a launch mode for the custom core.",
            "Enter the CLI arguments template.",
            "Running core",
            "Follow default",
            "Follow protocol default",
            "Built-in core",
            "Set core",
            "Delete custom core \"{0}\"?",
            "Nodes and subscriptions using this core will revert to the default behavior.",
            "{0} configured",
            "Xray does not support node type {0}.",
            "Use custom core for imported nodes?",
            "Keep default",
            "Detected {0} imported {1} nodes. Choose whether to bind a custom core:",
            "Custom cores are configured for the imported protocols. Choose a core for each protocol:",
            "{0} ({1} nodes)",
            "The selected launch mode does not support this protocol.",
            "Enter the config file template.",
            "The CLI arguments template must reference the config file placeholder.",
            "Use config file template",
            "Config file format",
            "Config file template",
            "Live preview",
            "Click a placeholder to insert",
            "CLI arguments + config",
            "A scene pairs one node with one or more acceleration modes.",
            "Select at least one mode.",
            "TUN mode cannot be combined with other mode types.",
            "Only one Web Proxy mode can be selected.",
            "Only one Share mode can be selected.",
            "One or more modes in this scene no longer exist. Edit the scene to update its modes.",
            "Loopback filtering was disabled to prevent conflicts with Web Proxy mode.",
            "IP allowlists were relaxed to all IPs because another selected process mode proxies all IPs.",
            "Multiple DNS hosts were configured; using the first custom value.",
            "TUN adapter settings differ across modes; using the first mode's network configuration.",
            "Conflicting TUN routes were resolved in favor of bypass rules.",
            "Select modes",
            "TUN conflict",
            "Max 1",
            "Save to scene rules",
            "Create & attach scene rules",
            "{0} (Rules)",
            "On",
            "Follow global ({0})",
            "VMess and VLESS on Xray, excluding XHTTP",
            "Connect the last used scene",
            "Connect the last used scene after sign-in",
            "The node changed. Reopen the editor and try again.",
            "Disable legacy V2Ray Mux for XHTTP."
        };

        try
        {
            i18N.Load("zh-CN");
            foreach (var key in keys)
                Assert.AreNotEqual(key, i18N.Translate(key), $"Missing zh-CN translation for: {key}");
        }
        finally
        {
            i18N.Load("en-US");
        }
    }

    [TestMethod]
    public void BuildSocks5ProxyUriAndCreateProxyHandleCredentials()
    {
        Assert.AreEqual("socks5://127.0.0.1:2801/", WebUtil.BuildSocks5ProxyUri(new SocksServer("0.0.0.0", 2801)));
        Assert.AreEqual("socks5://127.0.0.1:2801/", WebUtil.BuildSocks5ProxyUri(new SocksServer("[::]", 2801)));

        var authed = WebUtil.BuildSocks5ProxyUri(new SocksServer("::", 2801, "user@a:1", "p:2/3%"));
        Assert.AreEqual("socks5://user%40a%3A1:p%3A2%2F3%25@127.0.0.1:2801/", authed);

        var createProxy = typeof(WebUtil).GetMethod("CreateProxy", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.IsNotNull(createProxy);
        var proxy = (WebProxy)createProxy.Invoke(null, [$"  {authed}  "])!;
        Assert.AreEqual("socks5://127.0.0.1:2801/", proxy.Address!.AbsoluteUri);
        var credential = proxy.Credentials!.GetCredential(proxy.Address, "Basic");
        Assert.IsNotNull(credential);
        Assert.AreEqual("user@a:1", credential.UserName);
        Assert.AreEqual("p:2/3%", credential.Password);

        var unauthedProxy = (WebProxy)createProxy.Invoke(null, ["socks5://127.0.0.1:2801/"])!;
        Assert.IsNull(unauthedProxy.Credentials);

        using var client = WebUtil.CreateHttpClient(proxyServer: authed);
        Assert.IsNotNull(client);
    }

    [TestMethod]
    [DoNotParallelize]
    [DataRow("## SHA256")]
    [DataRow("## 校验和")]
    public void ReleaseHashesPreferTheirSectionAndFallBackOnlyWhenEmpty(string heading)
    {
        var original = UpdateChecker.LatestRelease;
        var hash = new string('a', 64);
        try
        {
            UpdateChecker.LatestRelease = new Release { body = $"| earlier.zip | {hash} |\n{heading}\n| invalid.7z | bad |\n" };
            Assert.AreEqual(("earlier.zip", hash), UpdateChecker.GetLatestUpdateFileNameAndHash());
            UpdateChecker.LatestRelease.body += $"| current.7z | {hash} |\n";
            Assert.AreEqual(("current.7z", hash), UpdateChecker.GetLatestUpdateFileNameAndHash());
            Assert.ThrowsExactly<InvalidOperationException>(() => UpdateChecker.GetLatestUpdateFileNameAndHash("earlier"));
        }
        finally
        {
            UpdateChecker.LatestRelease = original;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void UpdateCheckerExtractsWinUiZipFromReleaseNotes()
    {
        var original = UpdateChecker.LatestRelease;
        const string expectedHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        try
        {
            UpdateChecker.LatestRelease = new Release
            {
                tag_name = "2.0.2",
                body = $"""
                    ## 亮点

                    - WinUI release.

                    ## 下载与启动

                    1. 下载 `Netch-2.0.2-winui-x64.zip`。

                    ## SHA256

                    | 文件 | SHA256 |
                    | --- | --- |
                    | `Netch-2.0.2-winui-x64.zip` | `{expectedHash}` |
                    """
            };

            var (fileName, sha256) = UpdateChecker.GetLatestUpdateFileNameAndHash();
            Assert.AreEqual("Netch-2.0.2-winui-x64.zip", fileName);
            Assert.AreEqual(expectedHash, sha256);
        }
        finally
        {
            UpdateChecker.LatestRelease = original;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void UpdateCheckerSelectsDeploymentMatchingAssetAndDualSha256Rows()
    {
        var scAsset = new Asset { name = "Netch-2.0.1-winui-x64-self-contained.zip" };
        var fddAsset = new Asset { name = "Netch-2.0.1-winui-x64-framework-dependent.zip" };
        var legacyAsset = new Asset { name = "Netch-2.0.0-winui-x64.zip" };

        Assert.AreEqual(scAsset.name, UpdateChecker.SelectReleaseAsset([fddAsset, scAsset], selfContained: true)?.name);
        Assert.AreEqual(fddAsset.name, UpdateChecker.SelectReleaseAsset([fddAsset, scAsset], selfContained: false)?.name);
        Assert.AreEqual(scAsset.name, UpdateChecker.SelectReleaseAsset([scAsset, fddAsset], selfContained: true)?.name);
        Assert.AreEqual(fddAsset.name, UpdateChecker.SelectReleaseAsset([scAsset, fddAsset], selfContained: false)?.name);

        Assert.AreEqual(legacyAsset.name, UpdateChecker.SelectReleaseAsset([legacyAsset], selfContained: true)?.name);
        Assert.AreEqual(legacyAsset.name, UpdateChecker.SelectReleaseAsset([legacyAsset], selfContained: false)?.name);

        Assert.IsNull(UpdateChecker.SelectReleaseAsset([fddAsset], selfContained: true));
        Assert.AreEqual(fddAsset.name, UpdateChecker.SelectReleaseAsset([fddAsset], selfContained: false)?.name);

        Assert.AreEqual(scAsset.name, UpdateChecker.SelectReleaseAsset([scAsset], selfContained: true)?.name);
        Assert.AreEqual(scAsset.name, UpdateChecker.SelectReleaseAsset([scAsset], selfContained: false)?.name);

        Assert.IsNull(UpdateChecker.SelectReleaseAsset(null, selfContained: true));
        Assert.IsNull(UpdateChecker.SelectReleaseAsset([new Asset { name = "Netch-2.0.1-winui-arm64.zip" }], selfContained: false));

        Assert.IsTrue(UpdateChecker.ResolveIsSelfContained(typeof(CoreAssets).Assembly));
        var ctor = typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!;
        var fddAsm = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Netch.Test.Fdd"),
            AssemblyBuilderAccess.Run,
            [new CustomAttributeBuilder(ctor, ["DeploymentMode", UpdateChecker.FrameworkDependentDeploymentMode])]);
        var scAsm = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Netch.Test.Sc"),
            AssemblyBuilderAccess.Run,
            [new CustomAttributeBuilder(ctor, ["DeploymentMode", UpdateChecker.SelfContainedDeploymentMode])]);
        Assert.IsFalse(UpdateChecker.ResolveIsSelfContained(fddAsm));
        Assert.IsTrue(UpdateChecker.ResolveIsSelfContained(scAsm));

        var original = UpdateChecker.LatestRelease;
        const string scHash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        const string fddHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        try
        {
            UpdateChecker.LatestRelease = new Release
            {
                tag_name = "2.0.1",
                body = $"""
                    ## 中文更新日志
                    - 双打包格式支持。

                    ## SHA256

                    | 文件 / File | SHA256 |
                    | --- | --- |
                    | `Netch-2.0.1-winui-x64-self-contained.zip` | `{scHash}` |
                    | `Netch-2.0.1-winui-x64-framework-dependent.zip` | `{fddHash}` |
                    """
            };

            var (defaultFile, defaultHash) = UpdateChecker.GetLatestUpdateFileNameAndHash();
            Assert.AreEqual("Netch-2.0.1-winui-x64-self-contained.zip", defaultFile);
            Assert.AreEqual(scHash, defaultHash);

            var (fddFile, resolvedFddHash) = UpdateChecker.GetLatestUpdateFileNameAndHash("framework-dependent");
            Assert.AreEqual("Netch-2.0.1-winui-x64-framework-dependent.zip", fddFile);
            Assert.AreEqual(fddHash, resolvedFddHash);
        }
        finally
        {
            UpdateChecker.LatestRelease = original;
        }
    }

    [TestMethod]
    [DoNotParallelize]
    public void PrereleaseVersionOrderingAndBilingualReleaseNotesParseCorrectly()
    {
        Assert.AreEqual("2.2.0", UpdateChecker.Version);
        Assert.AreEqual("2.0.0", UpdateChecker.ResolveVersion("2.0.0"));
        Assert.AreEqual("2.0.0-beta4", UpdateChecker.ResolveVersion("2.0.0-beta4"));
        Assert.AreEqual("2.0.0-beta4", UpdateChecker.ResolveVersion("2.0.0-beta4+19c547e"));
        Assert.AreEqual("2.0.1", UpdateChecker.ResolveVersion("v2.0.1"));
        Assert.AreEqual("2.0.0", UpdateChecker.ResolveVersion(string.Empty, new Version(2, 0, 0, 0)));

        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0-beta1", "1.9.7") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0-beta2", "2.0.0-beta1") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0-beta3", "2.0.0-beta2") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0-beta4", "2.0.0-beta3") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0", "2.0.0-beta1") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0", "2.0.0-beta2") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0", "2.0.0-beta3") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0", "2.0.0-beta.1") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("2.0.0-beta.2", "2.0.0-beta.1") > 0);
        Assert.IsTrue(VersionUtil.CompareVersion("1.15.0", "1.15.0-alpha.7") > 0);
        Assert.AreEqual(0, VersionUtil.CompareVersion("2.0.0-beta1", "2.0.0-beta1"));

        var original = UpdateChecker.LatestRelease;
        const string expectedHash = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        try
        {
            UpdateChecker.LatestRelease = new Release
            {
                tag_name = "2.0.0-beta1",
                prerelease = true,
                body = $"""
                    > [!NOTE]
                    > Pre-release note.

                    ## 中文更新日志
                    - 重构 WinUI 3 客户端。

                    ## English Changelog
                    - Rewrote the desktop client with WinUI 3.

                    ## 下载与启动 / Download & Launch

                    1. 下载 `Netch-2.0.0-beta1-winui-x64.zip`。
                    2. Download `Netch-2.0.0-beta1-winui-x64.zip`.

                    ## SHA256

                    | 文件 / File | SHA256 |
                    | --- | --- |
                    | `Netch-2.0.0-beta1-winui-x64.zip` | `{expectedHash}` |
                    """
            };

            var content = UpdateChecker.GetLatestReleaseContent();
            StringAssert.Contains(content, "## 中文更新日志");
            StringAssert.Contains(content, "## English Changelog");
            Assert.IsFalse(content.Contains("下载与启动", StringComparison.Ordinal));
            Assert.IsFalse(content.Contains("SHA256", StringComparison.Ordinal));

            var (fileName, sha256) = UpdateChecker.GetLatestUpdateFileNameAndHash();
            Assert.AreEqual("Netch-2.0.0-beta1-winui-x64.zip", fileName);
            Assert.AreEqual(expectedHash, sha256);
        }
        finally
        {
            UpdateChecker.LatestRelease = original;
        }
    }

    [TestMethod]
    public void DefaultModeBranchIsV2AndMigratesUntouchedMain()
    {
        var defaults = new Setting();
        Assert.AreEqual("v2", defaults.ModeBranch);
        Assert.AreEqual("Storage/mode-v2", defaults.ModeRepositoryPath);

        var untouched = new Setting
        {
            ModeRepository = "netchx/netch",
            ModeBranch = "main",
            ModeRepositoryPath = "Storage/mode"
        };
        Configuration.CheckSetting(untouched);
        Assert.AreEqual("v2", untouched.ModeBranch);

        var customRepo = new Setting
        {
            ModeRepository = "custom/netch",
            ModeBranch = "main",
            ModeRepositoryPath = "Storage/mode"
        };
        Configuration.CheckSetting(customRepo);
        Assert.AreEqual("main", customRepo.ModeBranch);

        var customBranch = new Setting
        {
            ModeRepository = "netchx/netch",
            ModeBranch = "dev",
            ModeRepositoryPath = "Storage/mode"
        };
        Configuration.CheckSetting(customBranch);
        Assert.AreEqual("dev", customBranch.ModeBranch);
    }
}
