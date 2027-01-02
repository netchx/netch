using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Netch.Controllers;
using Netch.Models;
using Netch.Models.Modes.TunMode;
using Netch.Servers;
using Netch.Utils;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using Windows.Win32.System.Services;
using static Netch.Interops.Redirector;

namespace Tests;

[TestClass]
[DoNotParallelize]
public class RedirectorStartupTests
{
    private sealed class Capture : ILogEventSink
    {
        internal readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [TestMethod]
    public async Task StartupErrorsReachTheLogViewerWithTheRightSource()
    {
        var previous = Log.Logger;
        var language = i18N.LangCode;
        var capture = new Capture();
        using var logger = new LoggerConfiguration().WriteTo.Sink(capture).CreateLogger();
        try
        {
            Log.Logger = logger;
            i18N.Load("zh-CN");
            var failure = new InitFailure("nf_init", -1, 0);
            var status = new SERVICE_STATUS
            {
                dwCurrentState = SERVICE_STATUS_CURRENT_STATE.SERVICE_STOPPED,
                dwWin32ExitCode = 31
            };
            var error = RedirectorStartException.Describe(failure, status);
            Assert.Contains("驱动启动失败", error.Message);
            Assert.Contains("Windows 错误码 31", error.Message);
            MainController.LogStartFailure(error);

            using var writer = new StringWriter();
            new MessageTemplateTextFormatter(Netch.Constants.OutputTemplate, CultureInfo.InvariantCulture)
                .Format(capture.Events.Single(), writer);
            var parsed = LogLineParser.Parse(writer.ToString().TrimEnd(), "netch", null, DateTime.MinValue);
            Assert.AreEqual("ERROR", parsed.LevelLabel);
            Assert.AreEqual("nf", parsed.Source);
            Assert.Contains("nf_init NF_STATUS=-1", parsed.Message);
            Assert.Contains("SERVICE_STOPPED", parsed.Message);
            Assert.Contains("WIN32_EXIT_CODE=31 (0x1F)", parsed.Message);
            Assert.Contains("SERVICE_EXIT_CODE=0", parsed.Message);

            i18N.Load("en-US");
            Assert.Contains("Windows error 31", RedirectorStartException.Describe(failure, status).Message);
            status.dwWin32ExitCode = 1077; // No attempt to start the service since boot.
            Assert.DoesNotContain("Windows error", RedirectorStartException.Describe(failure, status).Message);
            Assert.Contains("Restart Windows", RedirectorStartException.Describe(failure with { Code = -5 }, status).Message);
            status.dwWin32ExitCode = 31;
            status.dwCurrentState = SERVICE_STATUS_CURRENT_STATE.SERVICE_RUNNING;
            Assert.DoesNotContain("Windows error", RedirectorStartException.Describe(failure, status).Message);
            var denied = RedirectorStartException.Describe(failure, queryError: 5);
            Assert.Contains("nf_init NF_STATUS=-1", denied.Detail);
            Assert.Contains("status query failed (5)", denied.Detail);
            Assert.DoesNotContain("Windows error 5", denied.Message);

            capture.Events.Clear();
            await Assert.ThrowsExactlyAsync<MessageException>(() =>
                MainController.StartAsync(new HttpServer("127.0.0.1", 8080), new TunMode()));
            Assert.AreEqual(1, capture.Events.Count(e => e.Level == LogEventLevel.Error));
            Assert.IsFalse(capture.Events.Any(e => e.RenderMessage().Contains("Stop Main Controller")));
        }
        finally
        {
            Log.Logger = previous;
            i18N.Load(language);
        }
    }

    [TestMethod]
    public void LocalAndRuleFailuresKeepTheirOwnCodesWithoutConsultingDriverStatus()
    {
        var rule = RedirectorStartException.Create(new InitFailure("nf_addRule", -4, 22));
        Assert.Contains("nf_addRule NF_STATUS=-4 rule=22", rule.Detail);
        Assert.DoesNotContain("netfilter2", rule.Detail);
        var socket = RedirectorStartException.Create(new InitFailure("TCPHandler.bind", 10048, 0));
        Assert.AreEqual("Redirector TCPHandler.bind code=10048", socket.Detail);
        Assert.Contains("TCPHandler.bind", socket.Message);
    }
}
