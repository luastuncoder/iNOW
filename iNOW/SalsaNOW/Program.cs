using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;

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

        [STAThread]
        static async Task Main(string[] args)
        {
            // Clean steam environment before everything.
            // WE LEAVE THIS MANDATORY HERE DON'T MOVE OR DELETE.
            // WARNING: This must not change the environment Steam or SalsaSteam inherit. Do not modify
            // their environment, or the environment of programs they start, unless it is really, really needed.
            SteamDetach.RemoveSteamEnvironments();
            if (await BackupsApp.HandleCommandLineAsync(args)) return;

            string salsaNowTitle = "iNOW customizations for ZNOW V" + CurrentVersion();

            Console.Title = salsaNowTitle;

            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--apps-json" || args[i] == "-a") && i + 1 < args.Length)
                {
                    customAppsJsonPath = args[i + 1]; i++;
                }
            }

            Console.WriteLine(salsaNowTitle);
            Console.WriteLine("iNOW is a ZNOW add-on: the updater owns core startup and the desktop shell; iNOW applies extra persistence tasks.");
            Console.WriteLine("");

            if (!Directory.Exists(@"C:\Asgard"))
            {
                Console.WriteLine("[!] Not a GeForce NOW environment. Exiting...");
                await Task.Delay(5000); Environment.Exit(0);
            }

            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls13;
            ServicePointManager.DefaultConnectionLimit = 32;
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.UseNagleAlgorithm = false;

            // One iNOW instance per session. Acquire this before launching the upstream updater.
            if (!TryAcquireSingleInstance())
            {
                Console.WriteLine("[!] iNOW is already running. Exiting...");
                await Task.Delay(3000); Environment.Exit(0);
            }

            // Choose storage locally and start the updater before any iNOW customization or legacy
            // SalsaNOW startup work. This deliberately avoids the remote directory.json dependency.
            globalDirectory = ResolveFallbackGlobalDirectory();
            Directory.CreateDirectory(globalDirectory);
            SalsaLogger.Initialize(globalDirectory);
            SalsaLogger.Info("Using local persistent data path: " + globalDirectory);
            bool znowUpdaterStarted = await TryStartBundledZnowUpdaterAsync();
            if (!znowUpdaterStarted)
            {
                SalsaLogger.Warn("ZNOWUpdater could not be started; using iNOW's legacy fallback startup.");

                // Keep recovery mode available only when the updater could not take ownership.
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
                Console.WriteLine();
            }

            // Overlay stays loaded. Drop its process hooks before anything else is started.
            SteamDetach.DisarmOverlay();

            // Load configuration once to share settings across modules
            SalsaSettings.Load();
            Task dotNetInstall = DotNetInstaller.StartDotNetInstallAsync(cts.Token);
            _ = Task.Run(async () =>
            {
                try
                {
                    await dotNetInstall;
                    if (!DotNetInstaller.IsDesktopRuntimeInstalled("9.0"))
                    {
                        SalsaLogger.Error("Skipping Lively because the .NET 9 Desktop Runtime could not be installed.");
                        return;
                    }
                    await LivelyWallpaperInstaller.InstallAndApplyAsync(globalDirectory);
                }
                catch (Exception ex) { SalsaLogger.Error("Lively wallpaper setup failed: " + ex.Message); }
            });

            _ = Task.Run(() => BackgroundTasks.EnvironmentSetup());

            // Restore Waterfox before exposing the desktop to browser use. The service is a no-op
            // until RCLONE_CONF_B64 is configured; it never opens an OAuth or passphrase prompt.
            try { await RcloneBrowserBackupService.StartAsync(); }
            catch (Exception ex) { SalsaLogger.Error("rclone browser restore could not start: " + ex.Message); }

            // Apply the remaining iNOW customizations only after ZNOW is running. These are
            // independent of ZNOW's desktop shell; Waterfox is intentionally excluded from the
            // legacy local-profile junction list because rclone owns that profile now.
            _ = AutoPersist.BackupDesktopRegistry(cts.Token, globalDirectory);
            _ = AutoPersist.ApplyCustomRegistryFiles(globalDirectory);
            _ = Task.Run(() => AutoPersist.SetupGameSavesAsync(globalDirectory));
            _ = BrowserPersistence.SetupAsync(globalDirectory);

            // Fire and forget non-blocking background services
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
                SalsaLogger.Info("ZNOW owns Steam and the desktop shell; iNOW will not run its legacy core startup or replace the Shutdown Session menu.");
            }

            try { await Task.Delay(Timeout.Infinite, cts.Token); } catch (TaskCanceledException) { }
        }

        // SalsaSteamStartup.exe is installed and its desktop shortcut is made on every launch.
        // salsaSteam off (default): points Steam registry entries back at the original Steam if they still name
        // SalsaSteam, leaves SalsaSteam games where they are, then starts normal Steam the usual way
        // (UsgMethod.exe, steamui.zip). SalsaSteamStartup is not started.
        // salsaSteam on: none of that. SalsaSteam's games and registry are left alone and SalsaSteamLauncher
        // starts SalsaSteamStartup.exe, which launches 64-bit SalsaSteam.
        static async Task StartSteamAsync(string globalDirectory)
        {
            if (SalsaSettings.SalsaSteam)
            {
                await SalsaSteamLauncher.RunAsync(globalDirectory);
                return;
            }

            await Task.WhenAll(
                SalsaSteamLauncher.InstallAsync(globalDirectory),
                StartOriginalSteamAsync(globalDirectory));
        }

        static async Task StartOriginalSteamAsync(string globalDirectory)
        {
            await SalsaSteamRevert.RunAsync();
            await SteamManager.ShutdownServerAsync(globalDirectory);
        }

        // Held for the whole run so a second SalsaNOW can tell one is already running.
        private const string InstanceMutexName = @"Local\iNOW.SingleInstance";
        private static Mutex instanceMutex;

        static bool TryAcquireSingleInstance()
        {
            try
            {
                instanceMutex = new Mutex(false, InstanceMutexName);
                return instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                return true; // the previous SalsaNOW crashed without releasing it; this run owns it now
            }
            catch
            {
                return true; // can't check: run normally rather than never starting
            }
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
                    if (resource == null)
                        throw new FileNotFoundException("The bundled ZNOWUpdater.exe resource is missing.");

                    string temporaryPath = updaterPath + ".new";
                    using (var output = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        await resource.CopyToAsync(output);
                    if (File.Exists(updaterPath)) File.Delete(updaterPath);
                    File.Move(temporaryPath, updaterPath);
                }

                DateTime started = DateTime.Now;
                using (Process updater = Process.Start(new ProcessStartInfo
                {
                    FileName = updaterPath,
                    WorkingDirectory = updaterDirectory,
                    UseShellExecute = true
                }))
                {
                    if (updater == null)
                        throw new InvalidOperationException("Windows did not start ZNOWUpdater.exe.");
                    launched = true;
                    SalsaLogger.Info("Launched ZNOWUpdater.exe before iNOW customization work.");

                    DateTime deadline = DateTime.UtcNow.AddSeconds(30);
                    while (DateTime.UtcNow < deadline)
                    {
                        if (HasRecentZnowProcess(started))
                        {
                            SalsaLogger.Info("ZNOW process is running; continuing with iNOW add-ons.");
                            return true;
                        }
                        if (updater.HasExited)
                        {
                            await Task.Delay(1500);
                            if (HasRecentZnowProcess(started))
                                SalsaLogger.Info("ZNOW process started after its updater exited.");
                            else
                                SalsaLogger.Warn("Updater exited without a detectable ZNOW process; not starting a duplicate legacy core.");
                            return true;
                        }
                        await Task.Delay(500);
                    }

                    SalsaLogger.Warn("ZNOW startup is taking longer than 30 seconds; leaving its updater in control and suppressing the legacy duplicate startup.");
                    return true;
                }
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Could not launch bundled ZNOWUpdater.exe: " + ex.Message);
                return launched;
            }
        }

        private static bool HasRecentZnowProcess(DateTime launchedAt)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName("ZNOW"); }
            catch { return false; }
            try
            {
                foreach (Process process in processes)
                {
                    try
                    {
                        if (!process.HasExited && process.StartTime >= launchedAt.AddSeconds(-3))
                            return true;
                    }
                    catch { }
                }
                return false;
            }
            finally
            {
                foreach (Process process in processes) process.Dispose();
            }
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
                        File.Exists(Path.Combine(candidate, "SalsaNOW.log")))
                        return candidate;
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