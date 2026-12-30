using System.Globalization;
using Netch.Controllers;
using Netch.Utils;
using Serilog.Events;

namespace Netch.Services;

/// <summary>Process start-up steps shared by the front ends.</summary>
public static class Bootstrap
{
    public static string BinDirectory => Path.Combine(Global.NetchDir, "bin");

    /// <summary>False when Netch.App.exe was started without the rest of the release archive.</summary>
    public static bool BinariesPresent => Directory.Exists(BinDirectory) && Directory.EnumerateFileSystemEntries(BinDirectory).Any();

    /// <summary>Returns missing base core files under the bin directory.</summary>
    public static IReadOnlyList<string> GetMissingCoreFiles() => EnvironmentChecker.Inspect(Global.NetchDir).MissingCoreFiles;

    /// <summary>Makes the install directory the working directory and puts .\bin on PATH.</summary>
    public static void SetWorkingDirectory()
    {
        Directory.SetCurrentDirectory(Global.NetchDir);
        Environment.SetEnvironmentVariable("PATH", $"{Environment.GetEnvironmentVariable("PATH")};{BinDirectory}");
    }

    public static void PrepareDataDirectories() => PrepareDataDirectories(Global.NetchDir);

    internal static void PrepareDataDirectories(string root)
    {
        foreach (var item in new[] { "mode\\Custom", "data", "data\\pac", "logging" })
            Directory.CreateDirectory(Path.Combine(root, item));
    }

    /// <summary>Restores Windows system proxy if a previous WebProxy session exited unexpectedly.</summary>
    public static void RecoverStaleSystemProxy()
    {
        SystemProxyStateStore.RecoverStaleState();
    }

    internal static void CleanLogs(string path)
    {
        try
        {
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                try
                {
                    if (entry is DirectoryInfo directory)
                        directory.Delete(recursive: true);
                    else
                        entry.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(e, "Could not remove old log {Path}", entry.FullName);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Warning(e, "Could not enumerate old logs");
        }
    }

    public static void CleanTemporaryFiles(string root)
    {
        foreach (var file in new[] { Constants.TempConfig, Constants.TempRouteFile })
        {
            try { File.Delete(Path.Combine(root, file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Log.Warning(e, "Could not remove temporary file {File}", file);
            }
        }
    }

    public static void StartLogging()
    {
        CleanLogs(Path.Combine(Global.NetchDir, "logging"));

        Log.Logger = new LoggerConfiguration()
#if DEBUG
            .MinimumLevel.Verbose()
#else
            .MinimumLevel.Debug()
#endif
            .WriteTo.Async(c => c.File(Path.Combine(Global.NetchDir, Constants.LogFile),
                outputTemplate: Constants.OutputTemplate,
                rollOnFileSizeLimit: false))
            .WriteTo.Console(outputTemplate: Constants.OutputTemplate)
            .MinimumLevel.Override(@"Microsoft", LogEventLevel.Information)
            .Enrich.FromLogContext()
            .CreateLogger();
    }

    public static async Task LogEnvironmentAsync()
    {
        Log.Information("Netch Version: {Version}", $"{UpdateChecker.Owner}/{UpdateChecker.Repo}@{UpdateChecker.Version}");
        Log.Information("Deployment: {Mode}", UpdateChecker.IsSelfContained ? UpdateChecker.SelfContainedDeploymentMode : UpdateChecker.FrameworkDependentDeploymentMode);
        Log.Information("OS: {OSVersion}", Environment.OSVersion);
        Log.Information("SHA256: {Hash}", $"{await Utils.Utils.Sha256CheckSumAsync(Global.NetchExecutable)}");
        Log.Information("System Language: {Language}", CultureInfo.CurrentCulture.Name);

#if RELEASE
        if (Log.IsEnabled(LogEventLevel.Debug))
        {
            Task.Run(() => Log.Debug("Third-party Drivers:\n{Drivers}", string.Join(Constants.EOF, SystemInfo.SystemDrivers(false)))).Forget();
            Task.Run(() => Log.Debug("Running Processes: \n{Processes}", string.Join(Constants.EOF, SystemInfo.Processes(false)))).Forget();
        }
#endif
    }
}
