using System;
using System.Collections.Generic;
using System.IO;
using System.ServiceProcess;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.Models;
using Netch.Utils;

namespace Tests;

[TestClass]
public class NFDriverUninstallTests
{
    [TestMethod]
    public void UninstallStopsBeforeUnregisteringAndDeleting()
    {
        var steps = new List<string>();

        NFController.UninstallDriver(
            () => { steps.Add("stop"); return true; },
            () => { steps.Add("unregister"); return true; },
            () => steps.Add("delete"));

        CollectionAssert.AreEqual(new[] { "stop", "unregister", "delete" }, steps);
    }

    [TestMethod]
    public void StopFailurePreventsUnregisteringAndDeleting()
    {
        var steps = new List<string>();

        var error = Assert.ThrowsExactly<MessageException>(() => NFController.UninstallDriver(
            () => throw new InvalidOperationException("Stop failed"),
            () => { steps.Add("unregister"); return true; },
            () => steps.Add("delete")));

        StringAssert.Contains(error.Message, "Stop failed");
        Assert.AreEqual(0, steps.Count);
    }

    [TestMethod]
    public void UnregisterFailurePreventsDeleting()
    {
        var deleted = false;

        var error = Assert.ThrowsExactly<MessageException>(() => NFController.UninstallDriver(
            () => true, () => false, () => deleted = true));

        Assert.AreEqual(i18N.Translate("Failed to unregister the netfilter2 driver service."), error.Message);
        Assert.IsFalse(deleted);
    }

    [TestMethod]
    public void PendingDeletionPreventsDeleting()
    {
        var deleted = false;

        Assert.ThrowsExactly<MessageException>(() => NFController.UninstallDriver(
            () => true, () => throw new MessageException("Pending deletion"), () => deleted = true));

        Assert.IsFalse(deleted);
    }

    [TestMethod]
    public void MissingServiceStillDeletesDriverFile()
    {
        var path = Path.GetTempFileName();
        var unregistered = false;
        try
        {
            using var service = new ServiceController { ServiceName = $"NetchTest-{Guid.NewGuid():N}" };
            NFController.UninstallDriver(
                () => NFController.GetDriverStatus(service) is not null,
                () => { unregistered = true; return true; },
                () => File.Delete(path));

            Assert.IsFalse(unregistered);
            Assert.IsFalse(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void RetryAfterPartialRemovalOnlyDeletesTheRemainingFile()
    {
        var registered = true;
        var unregisterCount = 0;
        var attempts = 0;
        void Remove() => NFController.UninstallDriver(
            () => registered,
            () => { unregisterCount++; registered = false; return true; },
            () => { if (++attempts == 1) throw new IOException("Still in use"); });

        Assert.ThrowsExactly<MessageException>(Remove);
        Remove();
        Assert.AreEqual(1, unregisterCount);
        Assert.AreEqual(2, attempts);
    }

    [TestMethod]
    public void FileDeletionFailureReportsTheFailedStep()
    {
        var error = Assert.ThrowsExactly<MessageException>(() => NFController.UninstallDriver(
            () => true, () => true, () => throw new IOException("File in use")));

        StringAssert.Contains(error.Message, i18N.Translate("Failed to delete netfilter2.sys."));
        StringAssert.Contains(error.Message, "File in use");
    }
}
