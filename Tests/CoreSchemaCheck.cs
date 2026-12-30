using System;
using System.Diagnostics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Tests;

internal static class CoreSchemaCheck
{
    public static string Serialize(object config)
    {
        var json = JsonSerializer.Serialize(config, Netch.ProxyConfigJson.Instance.Object);
        using var legacy = JsonDocument.Parse(JsonSerializer.Serialize(config, Netch.Global.NewCustomJsonSerializerOptions()));
        using var generated = JsonDocument.Parse(json);
        Assert.IsTrue(JsonElement.DeepEquals(legacy.RootElement, generated.RootElement),
            "Generated core configuration differs from the reflection serializer.");
        return json;
    }

    public static async Task RunAsync(string executable, string arguments, string label, int timeoutMs = 15000)
    {
        using var timeout = new CancellationTokenSource(timeoutMs);
        using var process = Process.Start(new ProcessStartInfo(executable, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException($"Could not start {label}");

        // Either pipe can fill before the core exits, and a child can keep the pipes open.
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        var stdout = output.ReadToEndAsync();
        var stderr = error.ReadToEndAsync();
        var completion = Task.WhenAll(process.WaitForExitAsync(), stdout, stderr);
        try
        {
            await completion.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                await completion.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception e)
            {
                Assert.Fail($"{label} timed out and cleanup failed: {e.Message}");
            }
            Assert.Fail($"{label} timed out:\n{await stdout}\n{await stderr}");
        }

        if (process.ExitCode != 0)
            Assert.Fail($"{label} failed ({process.ExitCode}):\n{await stdout}\n{await stderr}");
    }
}
