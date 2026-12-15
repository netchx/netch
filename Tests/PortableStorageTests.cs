using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Services;

namespace Tests;

[TestClass]
public class PortableStorageTests
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("netch-storage-");
    private string Cache => Path.Combine(_root.FullName, "Netch.App");

    [TestCleanup]
    public void Cleanup() => _root.Delete(true);

    private string Bundle(string id, int days)
    {
        var path = Directory.CreateDirectory(Path.Combine(Cache, id)).FullName;
        foreach (var name in new[] { "Netch.App.dll", "Netch.Core.dll", "Netch.App.runtimeconfig.json" })
            File.WriteAllText(Path.Combine(path, name), "test");
        Directory.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(days));
        return path;
    }

    [TestMethod]
    public void OnlyOlderCompletedNetchBundlesAreRemoved()
    {
        var old = Bundle("old-01234567", -3);
        var current = Bundle("now_01234567", -2);
        var newer = Bundle("new_01234567", -1);
        var other = Bundle("other", -5);
        var partial = Bundle("bad_01234567", -5);
        File.Delete(Path.Combine(partial, "Netch.Core.dll"));
        var portable = Bundle("app_01234567", -4);
        Directory.CreateDirectory(Path.Combine(portable, "data"));
        BundleCache.CleanOldVersions(Cache, current + Path.DirectorySeparatorChar);
        Assert.IsFalse(Directory.Exists(old));
        foreach (var path in new[] { current, newer, other, partial, portable })
            Assert.IsTrue(Directory.Exists(path), path);
    }

    [TestMethod]
    public void InterruptedRetirementIsRetriedWithoutDeletingOtherDirectories()
    {
        var current = Bundle("now_01234567", 0);
        var retired = Directory.CreateDirectory(Path.Combine(Cache, ".netch-retired-" + Guid.NewGuid().ToString("N")));
        var other = Directory.CreateDirectory(Path.Combine(Cache, ".netch-retired-docs"));
        var file = Path.Combine(retired.FullName, "leftover.dll");
        using (File.Create(file))
            BundleCache.CleanOldVersions(Cache, current);
        Assert.IsTrue(File.Exists(file));
        BundleCache.CleanOldVersions(Cache, current);
        Assert.IsFalse(Directory.Exists(retired.FullName));
        Assert.IsTrue(Directory.Exists(other.FullName));
        Assert.IsTrue(Directory.Exists(current));
    }

    [TestMethod]
    public void CacheCleanupSkipsLockedBundlesAndUnrelatedRoots()
    {
        var old = Bundle("old_01234567", -2);
        var current = Bundle("now_01234567", -1);
        BundleCache.CleanOldVersions(Cache, _root.FullName);
        Assert.IsTrue(Directory.Exists(old));

        var file = Path.Combine(Directory.CreateDirectory(Path.Combine(old, "Assets")).FullName, "Netch.ico");
        using (File.Create(file))
            BundleCache.CleanOldVersions(Cache, current);
        Assert.IsTrue(File.Exists(Path.Combine(old, "Netch.App.dll")));
        Assert.IsTrue(File.Exists(file));

        BundleCache.CleanOldVersions(Cache, current);
        Assert.IsFalse(Directory.Exists(old));
        Assert.IsTrue(Directory.Exists(current));
    }
}
