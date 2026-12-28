using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class AtelierStartup
    {
        private const string LatestReleaseApi = "https://api.github.com/repos/mralanbourne/atelier/releases/latest";
        private const uint CreateBreakawayFromJob = 0x01000000;
        private const uint CreateNewProcessGroup = 0x00000200;
        private const int SwHide = 0;
        private static Mutex instanceMutex;

        public static async Task RunAsync()
        {
            Console.Title = "iNOW - Atelier";
            Console.WriteLine("iNOW Atelier edition startup");
            if (!Directory.Exists(@"C:\Asgard"))
            {
                Console.WriteLine("[!] Not a GeForce NOW environment. Exiting...");
                await Task.Delay(TimeSpan.FromSeconds(5));
                return;
            }

            try
            {
                instanceMutex = new Mutex(false, @"Local\iNOW.SingleInstance");
                if (!instanceMutex.WaitOne(0))
                {
                    SalsaLogger.Info("An iNOW edition is already running; Atelier startup is skipped.");
                    return;
                }
            }
            catch (AbandonedMutexException) { }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not acquire the iNOW single-instance mutex: " + ex.Message);
            }

            string globalDirectory = ResolveGlobalDirectory();
            Directory.CreateDirectory(globalDirectory);
            SalsaLogger.Initialize(globalDirectory);
            SalsaLogger.InitializeDebugLogs();
            SalsaLogger.Info("Starting iNOW Atelier edition. Atelier owns the desktop shell and animated wallpapers; ZNOWUpdater and Lively are not started.");

            string atelierExe;
            try
            {
                atelierExe = await DownloadLatestAtelierAsync().ConfigureAwait(false);
                int atelierPid = StartDetachedAtelier(atelierExe);
                if (atelierPid <= 0) throw new InvalidOperationException("Windows did not start Atelier.exe.");
                SalsaLogger.Info("Started detached Atelier.exe (PID " + atelierPid + ").");
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Atelier could not be downloaded or started: " + ex.Message);
                return;
            }

            await WaitForAtelierAndWaterfoxAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            SalsaLogger.Info("Atelier 5-second settle delay complete; continuing with shared iNOW automations.");

            try { await RcloneBrowserBackupService.RestoreAsync().ConfigureAwait(false); }
            catch (Exception ex) { SalsaLogger.Error("Atelier Waterfox restore could not start: " + ex.Message); }

            // Keep other shared startup downloads independent from Atelier's persistent desktop process.
            _ = Task.Run(() => ShareXPortableSetup.InstallAndLaunchAsync());
            await RcloneBrowserBackupService.DownloadRobloxInstallerAsync().ConfigureAwait(false);
            SteamDetach.DisarmOverlay();
            RcloneBrowserBackupService.StartBackgroundServices();
            ShutdownSessionMessageWindow.Start();

            Console.WriteLine("[+] All iNOW Atelier automations complete! Running silently in background...");
            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            ShowWindow(GetConsoleWindow(), SwHide);
            SalsaLogger.Info("Atelier edition console hidden; Waterfox backups and the Shutdown Session listener remain active.");
            await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
        }

        private static async Task<string> DownloadLatestAtelierAsync()
        {
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            Directory.CreateDirectory(downloads);
            string target = Path.Combine(downloads, "Atelier.exe");
            string temporary = target + ".download";
            string assetUrl;
            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(45) })
            {
                client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "iNOW");
                using (HttpResponseMessage response = await client.GetAsync(LatestReleaseApi).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    JObject release = JObject.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                    JArray assets = release["assets"] as JArray;
                    JToken asset = assets == null ? null : assets.FirstOrDefault(item =>
                        string.Equals((string)item["name"], "Atelier.exe", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace((string)item["browser_download_url"]));
                    assetUrl = asset == null ? null : (string)asset["browser_download_url"];
                    if (string.IsNullOrWhiteSpace(assetUrl))
                        throw new InvalidDataException("The latest Atelier release has no Atelier.exe asset.");
                    SalsaLogger.Info("Resolved latest Atelier.exe asset from GitHub release " + (string)release["tag_name"] + ".");
                }

                SalsaLogger.Info("Downloading latest Atelier.exe to " + target + ".");
                using (HttpResponseMessage response = await client.GetAsync(assetUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    long? expectedLength = response.Content.Headers.ContentLength;
                    using (Stream source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var destination = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                    {
                        byte[] buffer = new byte[1024 * 1024];
                        long downloaded = 0;
                        int read;
                        int lastPercent = -10;
                        while ((read = await source.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                        {
                            await destination.WriteAsync(buffer, 0, read).ConfigureAwait(false);
                            downloaded += read;
                            if (expectedLength.HasValue && expectedLength.Value > 0)
                            {
                                int percent = (int)(downloaded * 100 / expectedLength.Value);
                                if (percent >= lastPercent + 10 || percent == 100)
                                {
                                    lastPercent = percent;
                                    SalsaLogger.Info("Atelier.exe download progress: " + percent + "%.");
                                }
                            }
                        }
                        await destination.FlushAsync().ConfigureAwait(false);
                        if (downloaded < 1000000) throw new InvalidDataException("Downloaded Atelier.exe is unexpectedly small.");
                    }
                }
            }

            using (var file = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (file.ReadByte() != 'M' || file.ReadByte() != 'Z')
                    throw new InvalidDataException("Downloaded Atelier asset is not a Windows executable.");
            }
            try
            {
                if (File.Exists(target)) File.Replace(temporary, target, null);
                else File.Move(temporary, target);
            }
            catch
            {
                if (File.Exists(target)) File.Delete(target);
                File.Move(temporary, target);
            }
            SalsaLogger.Info("Latest Atelier.exe download completed (" + new FileInfo(target).Length + " bytes).");
            return target;
        }

        private static int StartDetachedAtelier(string executable)
        {
            var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
            ProcessInformation processInfo;
            var commandLine = new StringBuilder("\"" + executable + "\"");
            bool created = CreateProcess(executable, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateBreakawayFromJob | CreateNewProcessGroup, IntPtr.Zero, Path.GetDirectoryName(executable),
                ref startup, out processInfo);
            if (created)
            {
                try
                {
                    SalsaLogger.Info("Created Atelier.exe with CREATE_BREAKAWAY_FROM_JOB.");
                    return unchecked((int)processInfo.dwProcessId);
                }
                finally
                {
                    if (processInfo.hThread != IntPtr.Zero) CloseHandle(processInfo.hThread);
                    if (processInfo.hProcess != IntPtr.Zero) CloseHandle(processInfo.hProcess);
                }
            }

            int error = Marshal.GetLastWin32Error();
            SalsaLogger.Warn("CREATE_BREAKAWAY_FROM_JOB failed for Atelier.exe (Win32 " + error + "); retrying via UseShellExecute=true.");
            Process fallback = Process.Start(new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetDirectoryName(executable),
                UseShellExecute = true
            });
            if (fallback == null) return 0;
            try { return fallback.Id; }
            finally { fallback.Dispose(); }
        }

        private static async Task WaitForAtelierAndWaterfoxAsync(TimeSpan timeout)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            bool ready = false;
            while (DateTime.UtcNow < deadline)
            {
                bool atelierShellRunning = IsProcessRunning("Atelier");
                bool waterfoxReady = IsProcessRunning("waterfox") || IsWaterfoxExecutableInstalled() ||
                    Directory.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Waterfox", "Profiles"));
                if (atelierShellRunning && waterfoxReady)
                {
                    ready = true;
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }

            if (ready)
                SalsaLogger.Info("Atelier shell process and Waterfox installation/profile are ready.");
            else
                SalsaLogger.Warn("Atelier/Waterfox readiness wait timed out after " + timeout.TotalSeconds + " seconds; continuing with shared iNOW automations.");
            // Atelier remains resident in the background. Readiness is based on presence, never its exit.
        }

        private static bool IsProcessRunning(string processName)
        {
            try
            {
                Process[] processes = Process.GetProcessesByName(processName);
                try { return processes.Length > 0; }
                finally { foreach (Process process in processes) process.Dispose(); }
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not query " + processName + " readiness: " + ex.Message);
                return false;
            }
        }

        private static bool IsWaterfoxExecutableInstalled()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string[] knownPaths =
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Waterfox", "waterfox.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Waterfox", "waterfox.exe"),
                Path.Combine(localAppData, "Waterfox", "waterfox.exe"),
                Path.Combine(localAppData, "Programs", "Waterfox", "waterfox.exe"),
                @"I:\Apps\SalsaNOW\Waterfox\waterfox.exe",
                @"I:\Apps\Waterfox\waterfox.exe"
            };
            if (knownPaths.Any(File.Exists)) return true;
            string apps = @"I:\Apps";
            try
            {
                if (Directory.Exists(apps))
                    foreach (string appDirectory in Directory.GetDirectories(apps))
                        if (File.Exists(Path.Combine(appDirectory, "Waterfox", "waterfox.exe")) ||
                            File.Exists(Path.Combine(appDirectory, "waterfox.exe"))) return true;
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not inspect I:\\Apps for Waterfox: " + ex.Message); }
            return false;
        }

        private static string ResolveGlobalDirectory()
        {
            string persistentDrive = @"I:\";
            string[] names = { "iNOW", "SalsaNOW", "ZNOW", "SalsaNOWFiles" };
            if (Directory.Exists(persistentDrive))
            {
                foreach (string name in names)
                {
                    string candidate = Path.Combine(persistentDrive, name);
                    if (Directory.Exists(Path.Combine(candidate, "Browser Data")) ||
                        File.Exists(Path.Combine(candidate, "iNOW.log")) ||
                        File.Exists(Path.Combine(candidate, "SalsaNOW.log"))) return candidate;
                }
                foreach (string name in names)
                {
                    string candidate = Path.Combine(persistentDrive, name);
                    if (Directory.Exists(candidate)) return candidate;
                }
                return Path.Combine(persistentDrive, "iNOW");
            }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iNOW");
        }

        private const int SwHide = 0;
        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfo
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
            public short wShowWindow, cbReserved2;
            public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public IntPtr hProcess, hThread;
            public uint dwProcessId, dwThreadId;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string applicationName, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags,
            IntPtr environment, string currentDirectory, ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);
    }
}
