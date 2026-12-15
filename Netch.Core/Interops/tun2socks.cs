using System.Diagnostics;
using System.Text;
using Netch.Utils;

namespace Netch.Interops
{
    public static class TUN2Socks
    {
        private static Process? _process;
        internal static Process? ActiveProcess => _process;

        public static bool Init(string interfaceName, string proxyHost, int proxyPort, string? username = null, string? password = null)
        {
            Log.Verbose("[tun2socks] init 开始");
            if (_process != null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        Log.Warning("[tun2socks] 已经在运行了");
                        return false;
                    }
                }
                catch (InvalidOperationException)
                {
                    // Process.Start failed previously, so the Process object has no associated process.
                }

                _process.Dispose();
                _process = null;
            }

            Process? process = null;
            try
            {
                var processPath = Path.Combine(Global.NetchDir, Constants.TUN2SocksFile);
                Log.Verbose("[tun2socks] Path: {Path}", processPath);

                var info = BuildStartInfo(processPath, interfaceName, proxyHost, proxyPort, username, password);

                process = new Process()
                {
                    StartInfo = info,
                    EnableRaisingEvents = true
                };

                if (process.Start())
                {
                    Log.Verbose("[tun2socks] 启动成功，正在创建虚拟网卡。");
                }
                else
                {
                    Log.Error("[tun2socks] 启动失败。");
                    process.Dispose();
                    return false;
                }

                _process = process;
                process.StandardInput.AutoFlush = true;

                Global.Job.AddProcess(process);
                ProcessTuning.Boost(process, "tun2socks");

                // 可选：异步读取输出
                _ = Task.Run(() => ReadOutputAsync(process));

                return true;
            }
            catch (Exception e)
            {
                Log.Error(e, $"[tun2socks] 尝试启动失败");
                if (process != null)
                {
                    try
                    {
                        if (!process.HasExited)
                            process.Kill();
                    }
                    catch
                    {
                        // The process may not have started or may have already exited.
                    }

                    process.Dispose();
                }

                _process = null;
                return false;
            }

        }

        /// <summary>
        /// 杀掉 tun2socks 进程
        /// </summary>
        /// <returns></returns>
        public static async Task<bool> FreeAsync()
        {
            var isSuccess = true;
            try
            {
                if (_process != null)
                {
                    try
                    {
                        if (!_process.HasExited)
                        {
                            _process.Kill(entireProcessTree: true);
                            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                            Log.Warning("[tun2socks] 已退出");
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // Process.Start failed and there is no associated process to stop.
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "[tun2socks] FreeAsync 失败");
                isSuccess = false;
            }
            finally
            {
                // 释放进程资源
                _process?.Dispose();
                _process = null;
            }
            return isSuccess;
        }

        public static ProcessStartInfo BuildStartInfo(string processPath, string interfaceName, string proxyHost, int proxyPort, string? username = null, string? password = null)
        {
            var info = new ProcessStartInfo(processPath)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                StandardErrorEncoding = Encoding.UTF8,
                StandardInputEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8
            };

            foreach (var argument in BuildArgs(interfaceName, proxyHost, proxyPort, username, password))
                info.ArgumentList.Add(argument);

            return info;
        }

        private static string[] BuildArgs(string interfaceName, string host, int port, string? username, string? password)
        {
            var proxy = new UriBuilder("socks5", host, port);
            if (!string.IsNullOrEmpty(username))
            {
                proxy.UserName = Uri.EscapeDataString(username);
                proxy.Password = Uri.EscapeDataString(password ?? "");
            }

#if DEBUG
            const string logLevel = "debug";
#else
            const string logLevel = "warn";
#endif
            return ["--device", $"tun://{interfaceName}", "--proxy", proxy.Uri.AbsoluteUri,
                "--mtu", "1500", "--loglevel", logLevel];
        }

        private static async Task ReadOutputAsync(Process p)
        {
            string logPath = Path.Combine(Global.NetchDir, "logging", "tun2socks.log");
            FileStream? logFileStream = null;
            StreamWriter? logStreamWriter = null;
            try
            {
                var logDir = Path.GetDirectoryName(logPath);
                if (!string.IsNullOrEmpty(logDir))
                    Directory.CreateDirectory(logDir);

                logFileStream = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, true);
                logStreamWriter = new StreamWriter(logFileStream, Encoding.UTF8) { AutoFlush = true };
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to open tun2socks log file \"{Path}\"", logPath);
                if (logFileStream != null)
                    await logFileStream.DisposeAsync();
                logFileStream = null;
            }

            await using var _logFileStream = logFileStream;
            await using var _logStreamWriter = logStreamWriter;
            using var writeLock = new SemaphoreSlim(1, 1);

            async Task WriteLogLineAsync(string message)
            {
                if (_logStreamWriter == null)
                    return;

                await writeLock.WaitAsync();
                try
                {
                    await _logStreamWriter.WriteLineAsync(message);
                }
                catch (Exception ex)
                {
                    Log.Verbose(ex, "Failed to write tun2socks log line");
                }
                finally
                {
                    writeLock.Release();
                }
            }

            Task ReadStreamAsync(StreamReader reader)
            {
                var prefix = "tun2socks";
                return Task.Run(async () =>
                {
                    string? line;
                    try
                    {
                        while ((line = await reader.ReadLineAsync()) != null)
                        {
                            await WriteLogLineAsync($"[{prefix}] {line}");
                        }
                    }
                    catch (Exception ex)
                    {
                        await WriteLogLineAsync($"[{prefix}] Stream read exception: {ex}");
                        Log.Error(ex.ToString());
                    }
                });
            }
            var stdoutTask = ReadStreamAsync(p.StandardOutput);
            var stderrTask = ReadStreamAsync(p.StandardError);

            await Task.WhenAll(stdoutTask, stderrTask);

            await WriteLogLineAsync("[tun2socks] Process exited.");
        }
    }
}
