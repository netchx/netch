#nullable enable
using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Models;
using Netch.Models.Modes;
using Netch.Models.Modes.ProcessMode;
using Netch.Services;
using Netch.Utils;

namespace Tests;

[TestClass]
[DoNotParallelize]
public class ModeReloadTests
{
    private Mode[] _savedModes = [];
    private DirectoryInfo _directory = null!;

    [TestInitialize]
    public void Initialize()
    {
        _savedModes = Netch.Global.Modes.ToArray();
        Netch.Global.Modes.Clear();
        _directory = Directory.CreateTempSubdirectory("netch-mode-reload-");
    }

    [TestCleanup]
    public void Cleanup()
    {
        Netch.Global.Modes.Clear();
        Netch.Global.Modes.AddRange(_savedModes);
        _directory.Delete(true);
    }

    private Redirector WriteMode(string name, string rule)
    {
        var mode = new Redirector { FullName = Path.Combine(_directory.FullName, name), Handle = [rule] };
        mode.Remark["en"] = name;
        mode.WriteFile();
        return mode;
    }

    [TestMethod]
    public void SingleReloadReplacesOnlyTargetAndAcceptsAnOlderInstance()
    {
        var target = WriteMode("target.json", "old.exe");
        var other = WriteMode("other.json", "other.exe");
        Netch.Global.Modes.AddRange([target, other]);
        WriteMode("target.json", "new.exe");
        WriteMode("other.json", "changed.exe");

        var reloaded = (Redirector)ModeService.Instance.Reload(target);
        Assert.AreNotSame(target, reloaded);
        CollectionAssert.AreEqual(new[] { "new.exe" }, reloaded.Handle);
        Assert.AreSame(other, Netch.Global.Modes.Single(mode => mode.FullName == other.FullName));
        CollectionAssert.AreEqual(new[] { "other.exe" }, other.Handle);
        Assert.IsNotNull(reloaded.FilterTCP);

        WriteMode("target.json", "newer.exe");
        var newer = (Redirector)ModeService.Instance.Reload(target);
        CollectionAssert.AreEqual(new[] { "newer.exe" }, newer.Handle);
        Assert.AreEqual(2, Netch.Global.Modes.Count);
    }

    [TestMethod]
    public void SingleReloadKeepsOldInstanceWhenFileIsInvalidOrMissing()
    {
        var target = WriteMode("target.json", "old.exe");
        Netch.Global.Modes.Add(target);
        var notifications = 0;
        void Changed() => notifications++;
        AppEvents.ModesChanged += Changed;
        try
        {
            File.WriteAllText(target.FullName, "{");
            Assert.Throws<System.Text.Json.JsonException>(() => ModeService.Instance.Reload(target));
            Assert.AreSame(target, Netch.Global.Modes.Single());
            File.Delete(target.FullName);
            Assert.ThrowsExactly<FileNotFoundException>(() => ModeService.Instance.Reload(target));
            Assert.AreSame(target, Netch.Global.Modes.Single());
            Assert.AreEqual(0, notifications);
        }
        finally
        {
            AppEvents.ModesChanged -= Changed;
        }
    }

    [TestMethod]
    public void FullReloadSynchronizesDiskAndRetainsPreviouslyLoadedInvalidFiles()
    {
        var changed = WriteMode("changed.json", "old.exe");
        var deleted = WriteMode("deleted.json", "deleted.exe");
        var broken = WriteMode("broken.json", "keep.exe");
        Netch.Global.Modes.AddRange([changed, deleted, broken]);
        WriteMode("changed.json", "new.exe");
        WriteMode("added.JSON", "added.exe");
        File.Delete(deleted.FullName);
        File.WriteAllText(broken.FullName, "{");
        File.WriteAllText(Path.Combine(_directory.FullName, "invalid.json"), "{");
        File.WriteAllText(Path.Combine(_directory.FullName, ModeService.ManifestFileName), "{}");
        File.WriteAllText(Path.Combine(_directory.FullName, "ignore.h"), "not a mode");
        var notifications = 0;
        void Changed() => notifications++;
        AppEvents.ModesChanged += Changed;
        try
        {
            var errors = ModeService.Instance.Reload(_directory.FullName);
            Assert.AreEqual(2, errors.Count);
            Assert.AreEqual(3, Netch.Global.Modes.Count);
            CollectionAssert.AreEqual(new[] { "new.exe" }, ((Redirector)Netch.Global.Modes.Single(mode =>
                mode.FullName == changed.FullName)).Handle);
            Assert.IsFalse(Netch.Global.Modes.Any(mode => mode.FullName == deleted.FullName));
            Assert.AreSame(broken, Netch.Global.Modes.Single(mode => mode.FullName == broken.FullName));
            Assert.IsTrue(Netch.Global.Modes.Any(mode => Path.GetFileName(mode.FullName) == "added.JSON"));
            Assert.AreEqual(1, notifications);

            var previous = Netch.Global.Modes.ToArray();
            Assert.ThrowsExactly<DirectoryNotFoundException>(() =>
                ModeService.Instance.Reload(Path.Combine(_directory.FullName, "missing")));
            CollectionAssert.AreEqual(previous, Netch.Global.Modes);
            Assert.AreEqual(1, notifications);
        }
        finally
        {
            AppEvents.ModesChanged -= Changed;
        }
    }
}
