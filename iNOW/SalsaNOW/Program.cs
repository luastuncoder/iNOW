using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using Newtonsoft.Json;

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
        private static bool earlyFallbackSelected;

        [STAThread]
        static async Task Main(string[] args)
        {
            // Clean steam environment before everything.
            // WE LEAVE THIS MANDATORY HERE DON'T MOVE OR DELETE.
            // WARNING: This must not change the environment Steam or SalsaSteam inherit. Do not modify
            // their environment, or the environment of programs they start, unless it is really, really needed.
            SteamDetach.RemoveSteamEnvironments();
            if (await BackupsApp.HandleCommandLineAsync(args)) return;

            string iNowTitle = "iNOW customizations for ZNOW V" + CurrentVersion();

            Console.Title = iNowTitle;

            for (int i = 0; i < args.Length; i++)
            {
                if ((args[i] == "--apps-json" || args[i] == "-a") && i + 1 < args.Length)
                {
                    customAppsJsonPath = args[i + 1]; i++;
                }
            }

            Console.WriteLine(iNowTitle);
            Console.WriteLine("ZNOW provides the session startup; iNOW applies its extra persistence and customization tasks after ZNOW starts.");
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

            // Recovery mode prompt
            const string text = "Press DEL key for recovery mode";
            DateTime start = DateTime.Now;
            DateTime end = start.AddSeconds(1.5);

            while (DateTime.Now < end)
            {
                if (Console.KeyAvailable)
                {
                    var key = Console.ReadKey(true);

                    if (key.Key == ConsoleKey.Delete)
                    {
                        // Clear the prompt line
                        Console.Write("\r" + new string(' ', Console.BufferWidth - 1) + "\r");

                        Console.WriteLine("Recovery mode selected.");
                        await RecoveryMode.ShowRecoveryPrompt();
                        return;
                    }
                }

                int dots = Math.Min((int)(DateTime.Now - start).TotalSeconds + 1, 3);

                Console.Write($"\r{text}{new string('.', dots)}");

                Thread.Sleep(10);
            }

            // Clear the prompt line before continuing
            Console.Write("\r" + new string(' ', Console.BufferWidth - 1) + "\r");

            // One SalsaNOW per session. A second one would re-download UsgMethod.exe, steamui.zip and
            // SalsaSteamStartup.exe while the first one's copies are running, and start Steam a second time.
            // Checked after the recovery prompt so recovery mode stays reachable while SalsaNOW runs.
            if (!TryAcquireSingleInstance())
            {
                Console.WriteLine("[!] iNOW is already running. Exiting...");
                await Task.Delay(3000); Environment.Exit(0);
            }

            // Choose the persistent data root without waiting on the old SalsaNOW directory
            // manifest, then start ZNOW before iNOW performs any of its customizations.
            globalDirectory = ResolveFallbackGlobalDirectory();
            Directory.CreateDirectory(globalDirectory);
            SalsaLogger.Initialize(globalDirectory);
            earlyFallbackSelected = true;
            SalsaLogger.Info("Selected the persistent data directory before ZNOW startup: " + globalDirectory);

            bool znowUpdaterStarted = await TryStartZnowUpdaterAndWaitAsync();

            // Keep iNOW's persistence/customization work, but don't start a second copy of
            // ZNOW's app-install/Steam flow when its updater is available.
            await Startup();

            // Overlay stays loaded. Drop its process hooks before anything else is started.
            SteamDetach.DisarmOverlay();

            // Load configuration once to share settings across modules
            SalsaSettings.Load();

            _ = Task.Run(() => BackgroundTasks.EnvironmentSetup());

            // Apply iNOW-specific work only after ZNOW has been observed running, but isolate
            // potentially slow downloads, profile copies, and OAuth prompts so the customization
            // process never holds the session at a blank/idle screen.
            _ = StartBackgroundStep("Registry backup", () => AutoPersist.BackupDesktopRegistry(cts.Token, globalDirectory));
            _ = StartBackgroundStep("Custom registry files", () => AutoPersist.ApplyCustomRegistryFiles(globalDirectory));
            Task gameSavePersistence = StartBackgroundStep("Game-save persistence", () => AutoPersist.SetupGameSavesAsync(globalDirectory));
            Task browserPersistence = StartBackgroundStep("Browser persistence", () => BrowserPersistence.SetupAsync(globalDirectory));
            _ = StartBackgroundStep("Google Drive backup", async () =>
            {
                await Task.WhenAll(gameSavePersistence, browserPersistence);
                try { await DriveBackupService.StartAsync(globalDirectory); }
                catch (OperationCanceledException) { SalsaLogger.Info("Google Drive persistence was skipped for this session."); }
                catch (Exception ex) { SalsaLogger.Error("Google Drive persistence could not start: " + ex.Message); }
            });

            // Fire-and-forget session services. Runtime provisioning is limited to Lively's .NET 9
            // dependency and runs independently; it must not hold up the visible ZNOW session or menu.
            _ = BackgroundTasks.StartShortcutsSavingAsync(globalDirectory, cts.Token);
            _ = BackgroundTasks.StartTerminateGFNExplorerShellAsync(cts.Token);
            _ = BackgroundTasks.StartEacWatcherAsync(cts.Token);
            _ = BackgroundTasks.StartBrickPreventionAsync(cts.Token);
            Task dotNetInstall = DotNetInstaller.StartDotNetInstallAsync(cts.Token);
            StartBackgroundStep("Lively wallpaper", async () =>
            {
                await dotNetInstall;
                if (!DotNetInstaller.IsDesktopRuntimeInstalled("9.0"))
                {
                    SalsaLogger.Error("Skipping Lively startup because the .NET 9 Desktop Runtime is unavailable.");
                    return;
                }
                await LivelyWallpaperInstaller.InstallAndApplyAsync(globalDirectory);
            });
            _ = Task.Run(() => NvidiaManager.EnableRTX());

            if (znowUpdaterStarted)
            {
                // ZNOW owns the desktop shell, including the SalsaNOW Start menu and its
                // Shutdown Session action. Do not replace it with iNOW's separate Open-Shell flow.
                SalsaLogger.Info("Leaving ZNOW's desktop shell and Shutdown Session menu in control.");
            }
            else
            {
                await Task.WhenAll(
                    DesktopInstaller.DesktopInstallAsync(globalDirectory),
                    AppInstaller.AppsInstallAsync(globalDirectory, customAppsJsonPath),
                    AppInstaller.AppsInstallSilentAsync(globalDirectory),
                    StartSteamAsync(globalDirectory));
                await FinalBackgroundTasks.FinalTasks(globalDirectory, cts.Token);
                await JumpIntoAction.StartAsync();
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

        private static Task StartBackgroundStep(string name, Func<Task> action)
        {
            return Task.Run(async () =>
            {
                try
                {
                    SalsaLogger.Info("Starting iNOW customization: " + name + ".");
                    await action();
                    SalsaLogger.Info("iNOW customization finished: " + name + ".");
                }
                catch (Exception ex)
                {
                    SalsaLogger.Error("iNOW customization failed (" + name + "): " + ex.Message);
                }
            });
        }

        private static async Task<bool> TryStartZnowUpdaterAndWaitAsync()
        {
            const string resourceName = "SalsaNOW.ZNOWUpdater.exe";
            string updaterDirectory = Path.Combine(globalDirectory, "Updater");
            string updaterPath = Path.Combine(updaterDirectory, "ZNOWUpdater.exe");

            try
            {
                Directory.CreateDirectory(updaterDirectory);
                using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName))
                {
                    if (resource == null)
                        throw new FileNotFoundException("The bundled ZNOWUpdater resource is missing.");

                    bool needsWrite = !File.Exists(updaterPath) || new FileInfo(updaterPath).Length != resource.Length;
                    if (needsWrite)
                    {
                        resource.Position = 0;
                        using (var output = new FileStream(updaterPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            resource.CopyTo(output);
                    }
                }

                DateTime launchStarted = DateTime.Now;
                using (Process updater = Process.Start(new ProcessStartInfo
                {
                    FileName = updaterPath,
                    WorkingDirectory = updaterDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = false
                }))
                {
                    if (updater == null)
                        throw new InvalidOperationException("Windows did not start ZNOWUpdater.exe.");

                    SalsaLogger.Info("Started bundled ZNOWUpdater.exe; waiting for the ZNOW process before applying iNOW customizations.");
                    DateTime deadline = DateTime.UtcNow.AddMinutes(3);
                    DateTime updaterExitedAt = DateTime.MinValue;
                    while (DateTime.UtcNow < deadline)
                    {
                        if (HasZnowProcessStartedSince(launchStarted))
                        {
                            SalsaLogger.Info("ZNOW is running; continuing with iNOW customizations.");
                            return true;
                        }

                        if (updater.HasExited)
                        {
                            if (updaterExitedAt == DateTime.MinValue)
                                updaterExitedAt = DateTime.UtcNow;
                            else if (DateTime.UtcNow - updaterExitedAt > TimeSpan.FromSeconds(2))
                                break;
                        }

                        await Task.Delay(500);
                    }
                }

                SalsaLogger.Warn("ZNOWUpdater started, but iNOW could not confirm a ZNOW process before its wait ended. Keeping ZNOW as the sole startup owner to avoid launching a duplicate SalsaNOW session.");
                return true;
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Could not start ZNOWUpdater.exe: " + ex.Message);
                return false;
            }
        }

        private static bool HasZnowProcessStartedSince(DateTime launchStarted)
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
                        if (!process.HasExited && process.StartTime >= launchStarted.AddSeconds(-2))
                            return true;
                    }
                    catch { }
                }
                return false;
            }
            finally
            {
                foreach (Process process in processes)
                    process.Dispose();
            }
        }

        static async Task Startup()
        {
            Exception lastManifestError = null;
            const string directoryManifestUrl = "https://salsanowfiles.work/jsons/directory.json";

            // The CDN occasionally fails DNS resolution in cloud sessions. Retry briefly, but do not
            // make app startup depend on that host: an existing persistent data directory is safer
            // than terminating iNOW before its local setup can run.
            for (int attempt = 1; attempt <= 3 && string.IsNullOrWhiteSpace(globalDirectory); attempt++)
            {
                try
                {
                    using (var wc = new WebClient())
                    {
                        string json = await wc.DownloadStringTaskAsync(new Uri(directoryManifestUrl));
                        var entries = JsonConvert.DeserializeObject<System.Collections.Generic.List<SavePath>>(json);
                        SavePath entry = entries == null ? null : entries.FirstOrDefault();
                        if (entry == null || string.IsNullOrWhiteSpace(entry.directoryCreate) || !Path.IsPathRooted(entry.directoryCreate))
                            throw new InvalidDataException("The directory manifest did not contain a valid absolute data path.");

                        string manifestDirectory = Path.GetFullPath(entry.directoryCreate);
                        Directory.CreateDirectory(manifestDirectory);
                        globalDirectory = manifestDirectory;
                    }
                }
                catch (Exception ex)
                {
                    lastManifestError = ex;
                    if (attempt < 3) await Task.Delay(TimeSpan.FromSeconds(attempt));
                }
            }

            bool usedFallback = earlyFallbackSelected || string.IsNullOrWhiteSpace(globalDirectory);
            if (usedFallback)
            {
                globalDirectory = ResolveFallbackGlobalDirectory();
                Directory.CreateDirectory(globalDirectory);
            }

            SalsaLogger.Initialize(globalDirectory);
            if (earlyFallbackSelected)
                SalsaLogger.Info("Using the selected persistent fallback path for this session: " + globalDirectory);
            else if (usedFallback)
                SalsaLogger.Warn("Could not load the remote data-directory manifest after 3 attempts; using fallback path " + globalDirectory + ". " + (lastManifestError == null ? "" : lastManifestError.Message));
            else
                SalsaLogger.Info("Loaded the persistent data-directory path from the remote manifest.");

            SteamDetach.LogDisarmResult();
            SalsaLogger.Info("Main directory created " + globalDirectory);
        }

        private static string ResolveFallbackGlobalDirectory()
        {
            const string persistentDrive = @"I:\";
            string[] preferredNames = { "iNOW", "SalsaNOW", "ZNOW", "SalsaNOWFiles" };

            if (Directory.Exists(persistentDrive))
            {
                // Prefer any existing iNOW/SalsaNOW location that already contains persisted state.
                foreach (string name in preferredNames)
                {
                    string candidate = Path.Combine(persistentDrive, name);
                    if (HasExistingPersistentState(candidate)) return candidate;
                }

                // The manifest may have chosen a custom folder name; reuse it if its data markers exist.
                try
                {
                    foreach (string candidate in Directory.GetDirectories(persistentDrive))
                        if (HasExistingPersistentState(candidate)) return candidate;
                }
                catch { }

                // I: is documented by this environment as the persistent drive.
                foreach (string name in preferredNames)
                {
                    string candidate = Path.Combine(persistentDrive, name);
                    if (Directory.Exists(candidate)) return candidate;
                }
                return Path.Combine(persistentDrive, "iNOW");
            }

            // Local fallback lets startup continue outside GFN; unlike I:, this may not survive a reset.
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iNOW");
        }

        private static bool HasExistingPersistentState(string directory)
        {
            return Directory.Exists(Path.Combine(directory, "Game Saves")) ||
                   Directory.Exists(Path.Combine(directory, "Browser Data")) ||
                   Directory.Exists(Path.Combine(directory, "RegistryBackups")) ||
                   File.Exists(Path.Combine(directory, "SalsaNOW.log")) ||
                   File.Exists(Path.Combine(directory, "iNOW.log"));
        }
    }
}