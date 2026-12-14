using System;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Servers;
using Netch.Utils;

namespace Tests;

[TestClass]
public sealed class MieruTrafficPatternTests
{
    private const string Prefix = "mierus://user:demo@node.example?profile=Test&port=443&protocol=UDP&traffic-pattern=";

    [TestMethod]
    [DataRow("CIA+")] // seed, including a literal plus in the Base64 alphabet
    [DataRow("IgIYDA==")] // a minimum without a maximum
    [DataRow("IgQqAjAw")] // one hex prefix
    [DataRow("MgIQDw==")] // rotate right by 15
    [DataRow("MgIQEA==")] // rotate left by 1
    [DataRow("GgIQZCIEGAwgDCoGCP8BEP8BMgUIBBDwAQ==")] // all four nested options at their limits
    [DataRow("ggEBAA==")] // an unknown field must survive the round trip
    public void ValidMieruPatternsKeepTheOriginalBytes(string pattern)
    {
        var node = ShareLink.ParseText(Prefix + Uri.EscapeDataString(pattern)).Single();
        var restored = ShareLink.ParseText(ShareLink.GetShareLink(node)).Single();
        Assert.AreEqual(pattern, restored.ProtoExtra.MieruTrafficPattern);
        Assert.AreEqual(pattern, MihomoConfig.BuildProxy(restored, restored.Address)["traffic-pattern"]);
    }

    [TestMethod]
    [DataRow("AA==")] // field number zero
    [DataRow("CA==")] // truncated varint
    [DataRow("ChQeKA==")] // truncated length-delimited field
    [DataRow("GgIQZQ==")] // maxSleepMs = 101
    [DataRow("IgQYDSAK")] // nonce minimum = 13
    [DataRow("IgIgDQ==")] // nonce maximum = 13
    [DataRow("IgQYCiAJ")] // minimum = 10, maximum = 9
    [DataRow("IgQqAjB4")] // non-hex digits
    [DataRow("IgMqATA=")] // odd number of hex digits
    [DataRow("IhwqGjEyMTIxMjEyMTIxMjEyMTIxMjEyMTIxMjEy")] // 13-byte prefix
    [DataRow("KgMIgAI=")] // middle padding = 256
    [DataRow("KgMQgAI=")] // end padding = 256
    [DataRow("MgIIBQ==")] // unsupported low-entropy mode
    [DataRow("MgIQEQ==")] // both rotation nibbles set
    public void InvalidMieruPayloadsCannotPassAsValidBase64(string pattern)
    {
        var valid = Prefix + "CAE=";
        var node = ShareLink.ParseText(Prefix + Uri.EscapeDataString(pattern) + "\n" + valid, out var skipped).Single();
        Assert.AreEqual(1, skipped);
        Assert.AreEqual("CAE=", node.ProtoExtra.MieruTrafficPattern);
        node.ProtoExtra.MieruTrafficPattern = pattern;
        Assert.AreEqual("Invalid Mieru traffic pattern.", ServerEditorHelper.ValidateForSave(node, new MieruUtil()));
    }
}
