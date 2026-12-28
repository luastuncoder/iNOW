using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;

namespace SalsaNOW
{
    internal class Program
    {
        private static string CurrentVersion()
        {
            var info = (AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(
                typeof(Program).Assembly,
                typeof(AssemblyInformationalVersionAttribute));
            if (info != null && info.InformationalVersion.Length > 0)
                return info.InformationalVersion;

            Version version = typeof(Program).Assembly.GetName().Version;
            return version.ToString(3);
        }

        private static string globalDirectory = "";
        private static string currentPath = Directory.GetCurrentDirectory();
        private static readonly CancellationTokenSource cts = new CancellationTokenSource();
        private static string customAppsJsonPath = null;
        private const int SwHide = 0;

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetConsoleWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [STAThread]
        static async Task Main(string[] args)
        {
            // Preserve this required environment cleanup before launching Steam or ZNOW.
            SteamDetach.RemoveSteamEnvironments();
            if (await BackupsApp.HandleCommandLineAsync(args)) return;

#if ATELIER
            await AtelierStartup.RunAsync();
#else
            string appTitle = "iNOW customizations for ZNOW V" + CurrentVersion();
            Console.Title = "iNOW";
            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--apps-json" || args[i] == "-a") && i + 1 < args.Length)
                {
                    customAppsJsonPath = args[i + 1];
                    i++;
                }
            }

            Console.WriteLine(appTitle);
            Console.WriteLine("iNOW is a ZNOW add-on. ZNOW owns core startup and the desktop shell.");
            if (!Directory.Exists(@"C:\Asgard"))
            {
                Console.WriteLine("[!] Not a GeForce NOW environment. Exiting...");
                await Task.Delay(5000);
                Environment.Exit(0);
            }

            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;

            if (!TryAcquireSingleInstance())
            {
                Console.WriteLine("[!] iNOW is already running. Exiting...");
                await Task.Delay(3000);
                Environment.Exit(0);
            }

            globalDirectory = ResolveFallbackGlobalDirectory();
            Directory.CreateDirectory(globalDirectory);
            SalsaLogger.Initialize(globalDirectory);
            SalsaLogger.InitializeDebugLogs();
            SalsaLogger.Info("Using local persistent data path: " + globalDirectory);

            // The only non-ZNOW work before this barrier is environment sanitation needed so ZNOW
            // does not inherit Steam's injected variables. No legacy directory.json lookup occurs.
            bool znowUpdaterStarted = await TryStartBundledZnowUpdaterAsync();
            Console.Title = "iNOW";
            if (!znowUpdaterStarted)
            {
                SalsaLogger.Warn("ZNOWUpdater could not be started; using iNOW's legacy fallback startup.");
                const string recoveryPrompt = "Press DEL key for recovery mode";
                DateTime recoveryStart = DateTime.Now;
                while (DateTime.Now < recoveryStart.AddSeconds(1.5))
                {
                    if (Console.KeyAvailable && Console.ReadKey(true).Key == ConsoleKey.Delete)
                    {
                        Console.WriteLine("Recovery mode selected.");
                        await RecoveryMode.ShowRecoveryPrompt();
                        return;
                    }
                    int dots = Math.Min((int)(DateTime.Now - recoveryStart).TotalSeconds + 1, 3);
                    Console.Write($"\r{recoveryPrompt}{new string('.', dots)}");
                    Thread.Sleep(10);
                }
            }

            // Rclone bootstrap and Waterfox restore happen before any iNOW session customization.
            try { await RcloneBrowserBackupService.RestoreAsync(); }
            catch (Exception ex) { SalsaLogger.Error("rclone browser restore could not start: " + ex.Message); }

            // ShareX setup runs in the background after ZNOW and Waterfox restore are complete.
            _ = Task.Run(() => ShareXPortableSetup.InstallAndLaunchAsync());

            // ManualBats is copied by RestoreAsync when cloud configuration is available. Download
            // the Roblox installer immediately afterward, but never run it during startup.
            await RcloneBrowserBackupService.DownloadRobloxInstallerAsync();

            SteamDetach.DisarmOverlay();
            SalsaSettings.Load();
            _ = Task.Run(() => BackgroundTasks.EnvironmentSetup());

            // Keep Lively setup asynchronous, but only start it after ZNOW and Waterfox restore.
            Task dotNetInstall = DotNetInstaller.StartDotNetInstallAsync(cts.Token);
            Task livelySetup = Task.Run(async () =>
            {
                try
                {
                    await dotNetInstall;
                    if (!DotNetInstaller.IsDesktopRuntimeInstalled("9.0"))
                    {
                        SalsaLogger.Error("Skipping Lively because the .NET 9 Desktop Runtime could not be installed.");
                        return;
                    }
                    SalsaLogger.Info("Lively Wallpaper setup started.");
                    await LivelyWallpaperInstaller.InstallAndApplyAsync(globalDirectory);
                    SalsaLogger.Info("Lively Wallpaper setup completed.");
                }
                catch (Exception ex) { SalsaLogger.Error("Lively wallpaper setup failed: " + ex.Message); }
            });

            // The restore is complete and Lively setup is queued; keep the 3-minute backup timer and
            // shutdown observer alive independently of updater/ZNOW process exit.
            RcloneBrowserBackupService.StartBackgroundServices();
            ShutdownSessionMessageWindow.Start();

            _ = AutoPersist.BackupDesktopRegistry(cts.Token, globalDirectory);
            _ = AutoPersist.ApplyCustomRegistryFiles(globalDirectory);
            _ = Task.Run(() => AutoPersist.SetupGameSavesAsync(globalDirectory));
            _ = BrowserPersistence.SetupAsync(globalDirectory);
            _ = BackgroundTasks.StartShortcutsSavingAsync(globalDirectory, cts.Token);
            _ = BackgroundTasks.StartTerminateGFNExplorerShellAsync(cts.Token);
            _ = BackgroundTasks.StartEacWatcherAsync(cts.Token);
            _ = BackgroundTasks.StartBrickPreventionAsync(cts.Token);
            _ = Task.Run(() => NvidiaManager.EnableRTX());

            if (!znowUpdaterStarted)
            {
                await Task.WhenAll(
                    DesktopInstaller.DesktopInstallAsync(globalDirectory),
                    AppInstaller.AppsInstallAsync(globalDirectory, customAppsJsonPath),
                    AppInstaller.AppsInstallSilentAsync(globalDirectory),
                    StartSteamAsync(globalDirectory));
                await FinalBackgroundTasks.FinalTasks(globalDirectory, cts.Token);
                await JumpIntoAction.StartAsync();
            }
            else
            {
                SalsaLogger.Info("ZNOW owns core startup and the desktop shell; iNOW legacy core startup is suppressed.");
            }

            await livelySetup;
            Console.WriteLine("[+] All iNOW customizations complete! Running silently in background...");
            await Task.Delay(TimeSpan.FromSeconds(2));
            ShowWindow(GetConsoleWindow(), SwHide);

            // This keeps the async entry point alive as well; the foreground hidden window is a
            // second process-lifetime anchor and pumps WM_QUERYENDSESSION for the final backup.
            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (TaskCanceledException) { }
#endif
        }

        static async Task StartSteamAsync(string globalDirectory)
        {
            if (SalsaSettings.SalsaSteam)
            {
                await SalsaSteamLauncher.RunAsync(globalDirectory);
                return;
            }
            await Task.WhenAll(SalsaSteamLauncher.InstallAsync(globalDirectory), StartOriginalSteamAsync(globalDirectory));
        }

        static async Task StartOriginalSteamAsync(string globalDirectory)
        {
            await SalsaSteamRevert.RunAsync();
            await SteamManager.ShutdownServerAsync(globalDirectory);
        }

        private const string InstanceMutexName = @"Local\iNOW.SingleInstance";
        private static Mutex instanceMutex;

        static bool TryAcquireSingleInstance()
        {
            try
            {
                instanceMutex = new Mutex(false, InstanceMutexName);
                return instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException) { return true; }
            catch { return true; }
        }

        private static async Task<bool> TryStartBundledZnowUpdaterAsync()
        {
            const string resourceName = "SalsaNOW.ZNOWUpdater.exe";
            string updaterDirectory = Path.Combine(globalDirectory, "Updater");
            string updaterPath = Path.Combine(updaterDirectory, "ZNOWUpdater.exe");
            bool launched = false;
            try
            {
                Directory.CreateDirectory(updaterDirectory);
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (resource == null) throw new FileNotFoundException("Bundled ZNOWUpdater.exe resource is missing.");
                    string temporaryPath = updaterPath + ".new";
                    using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        await resource.CopyToAsync(output);
                    if (File.Exists(updaterPath)) File.Delete(updaterPath);
                    File.Move(temporaryPath, updaterPath);
                }

                int updaterProcessId = StartDetachedUpdater(updaterPath, updaterDirectory);
                if (updaterProcessId <= 0) throw new InvalidOperationException("Windows did not start ZNOWUpdater.exe.");
                launched = true;
                SalsaLogger.Info("Started detached ZNOWUpdater.exe (PID " + updaterProcessId + "); waiting for it to exit.");
                await WaitForUpdaterProcessExitAsync(updaterProcessId);
                try { await WaitForZnowSetupToSettleAsync(); }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("ZNOW readiness query failed; proceeding to iNOW customizations anyway: " + ex.Message);
                }
                return true;
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Could not complete the ZNOW startup barrier: " + ex.Message);
                if (launched) throw;
                return false;
            }
        }

        private const uint CreateBreakawayFromJob = 0x01000000;
        private const uint CreateNewProcessGroup = 0x00000200;

        private static int StartDetachedUpdater(string updaterPath, string workingDirectory)
        {
            var startup = new StartupInfo { cb = Marshal.SizeOf(typeof(StartupInfo)) };
            ProcessInformation processInfo;
            var commandLine = new StringBuilder("\"" + updaterPath + "\"");
            bool created = CreateProcess(updaterPath, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                CreateBreakawayFromJob | CreateNewProcessGroup, IntPtr.Zero, workingDirectory,
                ref startup, out processInfo);
            if (created)
            {
                try
                {
                    SalsaLogger.Info("Created ZNOWUpdater.exe with CREATE_BREAKAWAY_FROM_JOB.");
                    return unchecked((int)processInfo.dwProcessId);
                }
                finally
                {
                    if (processInfo.hThread != IntPtr.Zero) CloseHandle(processInfo.hThread);
                    if (processInfo.hProcess != IntPtr.Zero) CloseHandle(processInfo.hProcess);
                }
            }

            int error = Marshal.GetLastWin32Error();
            SalsaLogger.Warn("CREATE_BREAKAWAY_FROM_JOB failed (Win32 " + error + "); retrying via UseShellExecute=true.");
            Process fallback = Process.Start(new ProcessStartInfo
            {
                FileName = updaterPath,
                WorkingDirectory = workingDirectory,
                UseShellExecute = true
            });
            if (fallback == null) return 0;
            try { return fallback.Id; }
            finally { fallback.Dispose(); }
        }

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

        private static async Task WaitForUpdaterProcessExitAsync(int processId)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    Process[] processes = Process.GetProcessesByName("ZNOWUpdater");
                    bool running;
                    try { running = processes.Any(process => process.Id == processId); }
                    finally { foreach (Process process in processes) process.Dispose(); }
                    if (!running)
                    {
                        SalsaLogger.Info("ZNOWUpdater.exe exited.");
                        return;
                    }
                }
                catch (Exception ex)
                {
                    SalsaLogger.Warn("Could not query ZNOWUpdater.exe; continuing with readiness barrier: " + ex.Message);
                    return;
                }
                await Task.Delay(500);
            }
            SalsaLogger.Warn("ZNOWUpdater.exe wait timed out after 60 seconds; continuing with readiness barrier.");
        }

        private static async Task WaitForZnowSetupToSettleAsync()
        {
            // These are expected long-lived ZNOW/session processes, never transient setup blockers:
            // ZNOW.exe, conhost.exe, ToggleDesktop.exe, steam.exe, CtrlF4.exe, upc.exe,
            // CtrlTab.exe, WindowsMenuToggle.exe, and StartMenu.exe.
            DateTime deadline = DateTime.UtcNow.AddSeconds(60);
            bool ready = false;
            while (DateTime.UtcNow < deadline)
            {
                if (RcloneBrowserBackupService.IsWaterfoxInstalled() &&
                    IsProcessRunning("StartMenu") && IsProcessRunning("ToggleDesktop"))
                {
                    ready = true;
                    break;
                }

                TimeSpan remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2));
            }

            if (ready)
                SalsaLogger.Info("ZNOW barrier exit reason: ready (Waterfox.exe exists; StartMenu.exe and ToggleDesktop.exe are running).");
            else
                SalsaLogger.Warn("ZNOW barrier exit reason: timeout after 60 seconds; proceeding with iNOW customizations as requested.");

            await Task.Delay(TimeSpan.FromSeconds(5));
            SalsaLogger.Info("ZNOW 5-second settle delay complete; continuing with iNOW customizations.");
        }

        private static bool IsProcessRunning(string processName)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(processName); }
            catch { return false; }
            try { return processes.Any(process => { try { return !process.HasExited; } catch { return false; } }); }
            finally { foreach (Process process in processes) process.Dispose(); }
        }

        private static string ResolveFallbackGlobalDirectory()
        {
            const string persistentDrive = @"I:\";
            string[] names = { "iNOW", "SalsaNOW", "ZNOW", "SalsaNOWFiles" };
            if (Directory.Exists(persistentDrive))
            {
                foreach (string name in names)
                {
                    string candidate = Path.Combine(persistentDrive, name);
                    if (Directory.Exists(Path.Combine(candidate, "Game Saves")) ||
                        Directory.Exists(Path.Combine(candidate, "Browser Data")) ||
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
    }
}
