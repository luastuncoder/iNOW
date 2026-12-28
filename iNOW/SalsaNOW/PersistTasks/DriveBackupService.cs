using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace SalsaNOW
{
    /// <summary>Unattended rclone restore and backup for the Waterfox profile.</summary>
    internal static class RcloneBrowserBackupService
    {
        private const string RcloneDownloadUrl = "https://downloads.rclone.org/rclone-current-windows-amd64.zip";
        private const string Remote = "gdrive:Browser Data";
        private const string EmbeddedRcloneConfigBase64 = ""; // Never commit a populated credential value.
        private static readonly TimeSpan BackupInterval = TimeSpan.FromMinutes(3);
        private static readonly SemaphoreSlim SyncLock = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim FinalLock = new SemaphoreSlim(1, 1);
        private static string rcloneExe;
        private static string rcloneConfig;
        private static string waterfoxProfile;
        private static int finalBackupStarted;

        public static async Task DownloadRobloxInstallerAsync()
        {
            const string installerUrl = "https://www.roblox.com/download/client?os=win&renderingPlatform=nextjs";
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string installerPath = Path.Combine(downloads, "RobloxPlayerInstaller.exe");
            string temporaryPath = installerPath + ".download";
            if (File.Exists(installerPath))
            {
                SalsaLogger.Info("Roblox installer already exists; skipping download: " + installerPath);
                return;
            }

            try
            {
                Directory.CreateDirectory(downloads);
                SalsaLogger.Info("Roblox installer download started.");
                using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
                using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) })
                using (HttpResponseMessage response = await client.GetAsync(installerUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    long? expectedLength = response.Content.Headers.ContentLength;
                    using (Stream source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var destination = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                    {
                        byte[] buffer = new byte[81920];
                        long downloaded = 0;
                        int read;
                        int lastPercent = -1;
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
                                    SalsaLogger.Info("Roblox installer download progress: " + percent + "%.");
                                }
                            }
                        }
                        await destination.FlushAsync().ConfigureAwait(false);
                        if (downloaded == 0) throw new InvalidDataException("Roblox installer download was empty.");
                    }
                }

                if (File.Exists(installerPath))
                {
                    TryDeleteFile(temporaryPath);
                    SalsaLogger.Info("Roblox installer appeared during download; preserving the existing file and skipping replacement.");
                    return;
                }
                File.Move(temporaryPath, installerPath);
                SalsaLogger.Info("Roblox installer download completed: " + installerPath + " (" + new FileInfo(installerPath).Length + " bytes). It was not executed.");
            }
            catch (Exception ex)
            {
                TryDeleteFile(temporaryPath);
                SalsaLogger.Warn("Roblox installer download failed: " + ex.Message);
            }
        }

        public static async Task RestoreAsync()
        {
            SalsaLogger.Info("RcloneBootstrap: preparing rclone.exe and rclone.conf.");
            string encodedConfig = Environment.GetEnvironmentVariable("RCLONE_CONF_B64");
            if (string.IsNullOrWhiteSpace(encodedConfig)) encodedConfig = EmbeddedRcloneConfigBase64;
            if (string.IsNullOrWhiteSpace(encodedConfig))
            {
                SalsaLogger.Warn("Waterfox cloud sync disabled: set RCLONE_CONF_B64 to Base64 rclone.conf contents.");
                return;
            }

            string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "rclone");
            Directory.CreateDirectory(root);
            rcloneExe = Path.Combine(root, "rclone.exe");
            rcloneConfig = Path.Combine(root, "rclone.conf");

            byte[] configBytes;
            try
            {
                configBytes = Convert.FromBase64String(encodedConfig.Trim());
                if (configBytes.Length == 0) throw new InvalidDataException("Decoded rclone.conf is empty.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("RCLONE_CONF_B64 is invalid: " + ex.Message);
                return;
            }

            string tempConfig = rcloneConfig + ".tmp";
            File.WriteAllBytes(tempConfig, configBytes);
            if (File.Exists(rcloneConfig)) File.Delete(rcloneConfig);
            File.Move(tempConfig, rcloneConfig);
            await EnsureRcloneAsync(root);
            SalsaLogger.Info("RcloneBootstrap completed.");

            await StopWaterfoxAsync(TimeSpan.FromSeconds(3));
            waterfoxProfile = await FindOrCreateWaterfoxProfileAsync();
            if (string.IsNullOrEmpty(waterfoxProfile))
            {
                SalsaLogger.Error("Waterfox profile not found; cloud sync disabled for this session.");
                return;
            }

            string archivePath = Path.Combine(Path.GetTempPath(), "WaterfoxProfile.zip");
            try
            {
                SalsaLogger.Info("WaterfoxProfile.zip download started from " + Remote);
                try
                {
                    await RunRcloneAsync(new[] { "copyto", Remote + "/WaterfoxProfile.zip", archivePath, "--config", rcloneConfig },
                        TimeSpan.FromMinutes(20), CancellationToken.None).ConfigureAwait(false);
                    SalsaLogger.Info("WaterfoxProfile.zip download completed from the active archive.");
                }
                catch (Exception primaryDownloadError)
                {
                    SalsaLogger.Warn("Could not download the active Waterfox archive; trying the staged .new.zip fallback: " + primaryDownloadError.Message);
                    await RunRcloneAsync(new[] { "copyto", Remote + "/WaterfoxProfile.new.zip", archivePath, "--config", rcloneConfig },
                        TimeSpan.FromMinutes(20), CancellationToken.None).ConfigureAwait(false);
                    SalsaLogger.Info("WaterfoxProfile.zip download completed from the staged .new.zip fallback.");
                }

                // Validate every archived path before copying files into any local profile.
                using (ZipArchive archive = ZipFile.OpenRead(archivePath))
                {
                    foreach (ZipArchiveEntry entry in archive.Entries)
                    {
                        string normalized = entry.FullName.Replace('\\', '/');
                        if (Path.IsPathRooted(normalized) || normalized.StartsWith("/", StringComparison.Ordinal) ||
                            normalized.Split('/').Any(part => part == ".."))
                            throw new InvalidDataException("Waterfox archive contains an unsafe path.");
                    }
                }

                SalsaLogger.Info("Extracting WaterfoxProfile.zip to a temporary folder and applying its profile contents to every local profile.");
                await StopWaterfoxAsync(TimeSpan.Zero);
                string extractionRoot = Path.Combine(Path.GetTempPath(), "WaterfoxRestore-" + Guid.NewGuid().ToString("N"));
                using (var restoreGuard = new CancellationTokenSource())
                {
                    Task guard = Task.Run(() => PreventWaterfoxDuringRestoreAsync(restoreGuard.Token));
                    try
                    {
                        Directory.CreateDirectory(extractionRoot);
                        ZipFile.ExtractToDirectory(archivePath, extractionRoot);
                        string placesPath = Path.Combine(extractionRoot, "places.sqlite");
                        if (!File.Exists(placesPath))
                            placesPath = Directory.GetFiles(extractionRoot, "places.sqlite", SearchOption.AllDirectories)
                                .OrderBy(path => path.Length).FirstOrDefault();
                        if (string.IsNullOrEmpty(placesPath))
                            throw new InvalidDataException("WaterfoxProfile.zip does not contain places.sqlite.");
                        string restoredContents = Path.GetDirectoryName(placesPath);
                        WriteWaterfoxStartupPreferences(restoredContents);
                        CopyRestoredContentsToAllProfiles(restoredContents);
                        waterfoxProfile = FindLargestWaterfoxProfile() ?? waterfoxProfile;
                    }
                    finally
                    {
                        restoreGuard.Cancel();
                        try { await guard.ConfigureAwait(false); } catch (OperationCanceledException) { }
                        try { if (Directory.Exists(extractionRoot)) Directory.Delete(extractionRoot, true); }
                        catch (Exception ex) { SalsaLogger.Warn("Could not clean Waterfox restore staging folder: " + ex.Message); }
                    }
                }
                SalsaLogger.Info("Waterfox profile archive restored into every local profile folder.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Waterfox archive restore was skipped; existing profile was left intact when download failed: " + ex.Message);
            }
            finally { TryDeleteFile(archivePath); }

            WriteWaterfoxStartupPreferences();

            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            SalsaLogger.Info("ManualBats copy started to " + desktop + ".");
            try
            {
                Directory.CreateDirectory(desktop);
                await RunRcloneAsync(new[] { "copy", "gdrive:ManualBats", desktop, "--include", "*.bat", "--config", rcloneConfig },
                    TimeSpan.FromMinutes(5), CancellationToken.None).ConfigureAwait(false);
                SalsaLogger.Info("Manual .bat scripts copied to the desktop.");
            }
            catch (Exception ex) { SalsaLogger.Warn("Manual .bat download failed: " + ex.Message); }
        }

        private static void WriteWaterfoxStartupPreferences()
        {
            string profilesRoot = GetWaterfoxProfilesRoot();
            if (Directory.Exists(profilesRoot))
            {
                foreach (string profile in Directory.GetDirectories(profilesRoot))
                    WriteWaterfoxStartupPreferences(profile);
            }
            else if (!string.IsNullOrEmpty(waterfoxProfile))
            {
                WriteWaterfoxStartupPreferences(waterfoxProfile);
            }
        }

        private static void WriteWaterfoxStartupPreferences(string profileDirectory)
        {
            if (string.IsNullOrEmpty(profileDirectory) || !Directory.Exists(profileDirectory)) return;
            try
            {
                string userJsPath = Path.Combine(profileDirectory, "user.js");
                var lines = new System.Collections.Generic.List<string>();
                if (File.Exists(userJsPath)) lines.AddRange(File.ReadAllLines(userJsPath));
                lines.RemoveAll(line =>
                {
                    string trimmed = line.TrimStart();
                    return trimmed.StartsWith("user_pref(\"browser.startup.page\"", StringComparison.Ordinal) ||
                           trimmed.StartsWith("user_pref('browser.startup.page'", StringComparison.Ordinal) ||
                           trimmed.StartsWith("user_pref(\"browser.tabs.warnOnClose\"", StringComparison.Ordinal) ||
                           trimmed.StartsWith("user_pref('browser.tabs.warnOnClose'", StringComparison.Ordinal);
                });
                lines.Add("user_pref(\"browser.startup.page\", 3);");
                lines.Add("user_pref(\"browser.tabs.warnOnClose\", false);");
                File.WriteAllLines(userJsPath, lines);
                SalsaLogger.Info("Waterfox user.js configured for " + profileDirectory + ".");
            }
            catch (Exception ex) { SalsaLogger.Error("Could not update Waterfox user.js preferences: " + ex); }
        }

        private static void CopyRestoredContentsToAllProfiles(string restoredContents)
        {
            string profilesRoot = GetWaterfoxProfilesRoot();
            Directory.CreateDirectory(profilesRoot);
            string[] profiles = Directory.GetDirectories(profilesRoot);
            if (profiles.Length == 0)
            {
                if (string.IsNullOrEmpty(waterfoxProfile))
                    throw new DirectoryNotFoundException("Waterfox created no profile folders to restore.");
                Directory.CreateDirectory(waterfoxProfile);
                profiles = new[] { waterfoxProfile };
            }

            foreach (string profile in profiles)
            {
                foreach (string file in Directory.GetFiles(profile)) File.Delete(file);
                foreach (string directory in Directory.GetDirectories(profile)) Directory.Delete(directory, true);
                CopyDirectoryContents(restoredContents, profile);
                SalsaLogger.Info("Restored Waterfox profile contents into " + profile);
            }
        }

        private static void CopyDirectoryContents(string sourceDirectory, string targetDirectory)
        {
            foreach (string file in Directory.GetFiles(sourceDirectory))
            {
                string name = Path.GetFileName(file);
                if (name.Equals("parent.lock", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals(".parentlock", StringComparison.OrdinalIgnoreCase)) continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                File.Copy(file, Path.Combine(targetDirectory, name), true);
            }
            foreach (string directory in Directory.GetDirectories(sourceDirectory))
            {
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                string target = Path.Combine(targetDirectory, Path.GetFileName(directory));
                Directory.CreateDirectory(target);
                CopyDirectoryContents(directory, target);
            }
        }

        private static string GetWaterfoxProfilesRoot()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Waterfox", "Profiles");
        }

        public static void StartBackgroundServices()
        {
            if (string.IsNullOrEmpty(waterfoxProfile) || string.IsNullOrEmpty(rcloneConfig))
            {
                SalsaLogger.Warn("Waterfox remote backups are disabled; iNOW session keepalive will still run.");
                return;
            }

            SystemEvents.SessionEnding += OnSessionEnding;
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _ = Task.Run(() => AutoBackupLoopAsync(CancellationToken.None));
            _ = Task.Run(() => BackupAfterFirstWaterfoxLaunchAsync(CancellationToken.None));
            SalsaLogger.Info("Waterfox rclone backups are active at three-minute intervals.");
        }

        private static async Task EnsureRcloneAsync(string root)
        {
            if (File.Exists(rcloneExe) && new FileInfo(rcloneExe).Length > 1000000) return;
            string tempRoot = Path.Combine(Path.GetTempPath(), "iNOW-rclone-" + Guid.NewGuid().ToString("N"));
            string zipPath = Path.Combine(tempRoot, "rclone.zip");
            try
            {
                Directory.CreateDirectory(tempRoot);
                SalsaLogger.Info("Downloading rclone for Windows...");
                using (var client = new System.Net.WebClient())
                    await client.DownloadFileTaskAsync(new Uri(RcloneDownloadUrl), zipPath);
                using (ZipArchive archive = ZipFile.OpenRead(zipPath))
                {
                    ZipArchiveEntry entry = archive.Entries.FirstOrDefault(item =>
                        string.Equals(Path.GetFileName(item.FullName), "rclone.exe", StringComparison.OrdinalIgnoreCase));
                    if (entry == null || entry.Length < 1000000) throw new InvalidDataException("Invalid rclone archive.");
                    string staged = Path.Combine(tempRoot, "rclone.exe");
                    entry.ExtractToFile(staged, true);
                    string next = rcloneExe + ".new";
                    if (File.Exists(next)) File.Delete(next);
                    File.Copy(staged, next, true);
                    if (File.Exists(rcloneExe)) File.Delete(rcloneExe);
                    File.Move(next, rcloneExe);
                }
                SalsaLogger.Info("Installed rclone.exe to " + rcloneExe);
            }
            finally
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); }
                catch (Exception ex) { SalsaLogger.Warn("Could not clean rclone temp files: " + ex.Message); }
            }
        }

        private static async Task<string> FindOrCreateWaterfoxProfileAsync()
        {
            string profiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Waterfox", "Profiles");
            string profile = FindNewestDefaultRelease(profiles);
            if (profile != null) return profile;
            string exe = FindWaterfoxExecutable();
            if (string.IsNullOrEmpty(exe))
            {
                SalsaLogger.Warn("Waterfox executable not found; cannot initialize a profile.");
                return null;
            }
            SalsaLogger.Info("Initializing a new Waterfox profile briefly...");
            try
            {
                Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe) });
                await Task.Delay(TimeSpan.FromSeconds(4));
            }
            catch (Exception ex) { SalsaLogger.Warn("Waterfox initialization failed: " + ex.Message); }
            finally { await StopWaterfoxAsync(TimeSpan.FromSeconds(3)); }
            return FindNewestDefaultRelease(profiles);
        }

        internal static bool IsWaterfoxInstalled()
        {
            return !string.IsNullOrEmpty(FindWaterfoxExecutable());
        }

        private static string FindWaterfoxExecutable()
        {
            var paths = new System.Collections.Generic.List<string>
            {
                @"I:\Apps\SalsaNOW\Waterfox\waterfox.exe"
            };
#if ATELIER
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            paths.InsertRange(0, new[]
            {
                Path.Combine(localAppData, "Waterfox", "waterfox.exe"),
                Path.Combine(localAppData, "Programs", "Waterfox", "waterfox.exe"),
                @"I:\Apps\Waterfox\waterfox.exe"
            });
            try
            {
                string apps = @"I:\Apps";
                if (Directory.Exists(apps))
                    foreach (string appDirectory in Directory.GetDirectories(apps))
                        paths.Insert(0, Path.Combine(appDirectory, "Waterfox", "waterfox.exe"));
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not inspect I:\\Apps for Waterfox: " + ex.Message); }
#endif
            try
            {
                string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string shortcut = Path.Combine(userProfile, "Desktop", "Waterfox.lnk");
                if (!File.Exists(shortcut))
                    shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Waterfox.lnk");
                if (File.Exists(shortcut))
                {
                    Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                    if (shellType != null)
                    {
                        dynamic shell = Activator.CreateInstance(shellType);
                        dynamic link = shell.CreateShortcut(shortcut);
                        string target = link.TargetPath as string;
                        if (!string.IsNullOrWhiteSpace(target)) paths.Add(target);
                        if (shell != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
                    }
                }
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not resolve the Waterfox desktop shortcut: " + ex.Message); }
            paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Waterfox", "waterfox.exe"));
            paths.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Waterfox", "waterfox.exe"));
            return paths.FirstOrDefault(File.Exists);
        }

        private static string FindLargestWaterfoxProfile()
        {
            string profiles = GetWaterfoxProfilesRoot();
            try
            {
                if (!Directory.Exists(profiles)) return null;
                return Directory.GetDirectories(profiles)
                    .OrderByDescending(profile =>
                    {
                        string places = Path.Combine(profile, "places.sqlite");
                        return File.Exists(places) ? new FileInfo(places).Length : 0L;
                    })
                    .ThenByDescending(Directory.GetLastWriteTimeUtc)
                    .FirstOrDefault();
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not inspect Waterfox profiles for backup selection: " + ex.Message); return null; }
        }

        private static string FindNewestDefaultRelease(string profiles)
        {
            try
            {
                return Directory.Exists(profiles)
                    ? Directory.GetDirectories(profiles, "*.default-release").OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault()
                    : null;
            }
            catch (Exception ex) { SalsaLogger.Warn("Could not inspect Waterfox profiles: " + ex.Message); return null; }
        }

        private static async Task StopWaterfoxAsync(TimeSpan gracefulWait)
        {
            Process[] browsers;
            try { browsers = Process.GetProcessesByName("waterfox"); } catch { return; }
            foreach (Process browser in browsers)
            using (browser)
            {
                try
                {
                    if (browser.HasExited) continue;
                    try { browser.CloseMainWindow(); } catch { }
                    if (!await Task.Run(() => browser.WaitForExit((int)gracefulWait.TotalMilliseconds)))
                    {
                        browser.Kill();
                        await Task.Run(() => browser.WaitForExit(3000));
                    }
                }
                catch (Exception ex) { SalsaLogger.Warn("Could not stop Waterfox: " + ex.Message); }
            }
        }

        private static async Task PreventWaterfoxDuringRestoreAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await StopWaterfoxAsync(TimeSpan.Zero).ConfigureAwait(false);
                await Task.Delay(400, token).ConfigureAwait(false);
            }
        }

        private static async Task BackupAfterFirstWaterfoxLaunchAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    Process[] browsers = Process.GetProcessesByName("waterfox");
                    bool running = browsers.Length > 0;
                    foreach (Process browser in browsers) browser.Dispose();
                    if (running)
                    {
                        SalsaLogger.Info("Waterfox launch detected; scheduling an early backup in 60 seconds.");
                        await Task.Delay(TimeSpan.FromSeconds(60), token).ConfigureAwait(false);
                        await SyncLock.WaitAsync(token).ConfigureAwait(false);
                        try { await BackupAsync(false, token).ConfigureAwait(false); }
                        finally { SyncLock.Release(); }
                        return;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { SalsaLogger.Error("Early Waterfox backup failed: " + ex.Message); }
        }

        private static async Task AutoBackupLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(BackupInterval, token).ConfigureAwait(false);
                SalsaLogger.Info("Waterfox 3-minute backup tick started.");
                try
                {
                    await SyncLock.WaitAsync(token).ConfigureAwait(false);
                    try { await BackupAsync(false, token).ConfigureAwait(false); }
                    finally { SyncLock.Release(); }
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { SalsaLogger.Error("Periodic Waterfox backup failed: " + ex.Message); }
            }
        }

        private static async Task BackupAsync(bool final, CancellationToken token)
        {
            string profileToBackup = FindLargestWaterfoxProfile() ?? waterfoxProfile;
            if (string.IsNullOrEmpty(profileToBackup) || !Directory.Exists(profileToBackup)) return;
            waterfoxProfile = profileToBackup;
            if (final)
            {
                await StopWaterfoxAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            }

            string tempRoot = Path.GetTempPath();
            string stageDirectory = Path.Combine(tempRoot, "wf_stage");
            string archivePath = Path.Combine(tempRoot, "WaterfoxProfile.zip");
            try
            {
                if (Directory.Exists(stageDirectory)) Directory.Delete(stageDirectory, true);
                TryDeleteFile(archivePath);
                Directory.CreateDirectory(stageDirectory);
                CopyProfileTree(profileToBackup, stageDirectory, includeSqliteJournalFiles: final);
                EnsureStagedRecoverySessionStore(profileToBackup, stageDirectory);
                RemoveStorageOriginCaches(stageDirectory);
                ZipFile.CreateFromDirectory(stageDirectory, archivePath, CompressionLevel.Fastest, false);
                const long minimumSafeArchiveSize = 5L * 1024 * 1024;
                long stagedArchiveSize = new FileInfo(archivePath).Length;
                if (stagedArchiveSize <= minimumSafeArchiveSize)
                {
                    SalsaLogger.Warn("Skipping Waterfox upload because the staged archive is not larger than 5 MB; the existing Google Drive backup will not be touched.");
                    return;
                }

                string stagedRemote = Remote + "/WaterfoxProfile.new.zip";
                string activeRemote = Remote + "/WaterfoxProfile.zip";
                SalsaLogger.Info(final ? "Uploading archived final Waterfox profile to the staged remote file." : "Uploading archived periodic Waterfox profile to the staged remote file.");
                await RunRcloneAsync(new[] { "copyto", archivePath, stagedRemote, "--config", rcloneConfig,
                    "--drive-chunk-size", "128M" }, TimeSpan.FromMinutes(final ? 20 : 10), token).ConfigureAwait(false);

                try
                {
                    await RunRcloneAsync(new[] { "deletefile", activeRemote, "--config", rcloneConfig, "--drive-use-trash=false" },
                        TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (!IsRemoteFileMissingError(ex)) throw;
                    SalsaLogger.Info("No previous WaterfoxProfile.zip was present to delete; promoting the staged archive.");
                }

                await RunRcloneAsync(new[] { "moveto", stagedRemote, activeRemote, "--config", rcloneConfig },
                    TimeSpan.FromMinutes(5), token).ConfigureAwait(false);
                SalsaLogger.Info("Waterfox staged archive promoted to the active Google Drive backup.");
            }
            finally
            {
                try { if (Directory.Exists(stageDirectory)) Directory.Delete(stageDirectory, true); }
                catch (Exception ex) { SalsaLogger.Warn("Could not clean Waterfox staging folder: " + ex.Message); }
                TryDeleteFile(archivePath);
            }
        }

        private static void CopyProfileTree(string sourceDirectory, string targetDirectory, bool includeSqliteJournalFiles)
        {
            Directory.CreateDirectory(targetDirectory);
            foreach (string file in Directory.GetFiles(sourceDirectory))
            {
                string fileName = Path.GetFileName(file);
                if (fileName.Equals("parent.lock", StringComparison.OrdinalIgnoreCase) ||
                    fileName.Equals(".parentlock", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!includeSqliteJournalFiles &&
                    (fileName.EndsWith(".sqlite-wal", StringComparison.OrdinalIgnoreCase) ||
                     fileName.EndsWith(".sqlite-shm", StringComparison.OrdinalIgnoreCase)))
                    continue;
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                string targetFile = Path.Combine(targetDirectory, fileName);
                try { File.Copy(file, targetFile, true); }
                catch (IOException ex) when (string.Equals(fileName, "sessionstore.jsonlz4", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(targetFile);
                    SalsaLogger.Warn("sessionstore.jsonlz4 was locked during staging; will try recovery.jsonlz4: " + ex.Message);
                }
                catch (UnauthorizedAccessException ex) when (string.Equals(fileName, "sessionstore.jsonlz4", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(targetFile);
                    SalsaLogger.Warn("sessionstore.jsonlz4 was inaccessible during staging; will try recovery.jsonlz4: " + ex.Message);
                }
            }

            foreach (string directory in Directory.GetDirectories(sourceDirectory))
            {
                string directoryName = Path.GetFileName(directory);
                if (IsExcludedProfileDirectory(directoryName) ||
                    (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                    continue;
                CopyProfileTree(directory, Path.Combine(targetDirectory, directoryName), includeSqliteJournalFiles);
            }
        }

        private static bool IsExcludedProfileDirectory(string directoryName)
        {
            return string.Equals(directoryName, "cache2", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(directoryName, "startupCache", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(directoryName, "shader-cache", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(directoryName, "crashes", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(directoryName, "datareporting", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(directoryName, "minidumps", StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureStagedRecoverySessionStore(string sourceProfile, string stageDirectory)
        {
            string stagedSessionStore = Path.Combine(stageDirectory, "sessionstore.jsonlz4");
            bool usable = File.Exists(stagedSessionStore);
            if (usable)
            {
                try
                {
                    using (new FileStream(stagedSessionStore, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                }
                catch { usable = false; }
            }
            if (usable) return;

            string recovery = Path.Combine(sourceProfile, "sessionstore-backups", "recovery.jsonlz4");
            if (!File.Exists(recovery))
            {
                SalsaLogger.Warn("No sessionstore.jsonlz4 or recovery.jsonlz4 was available during profile staging.");
                return;
            }

            TryDeleteFile(stagedSessionStore);
            File.Copy(recovery, stagedSessionStore, true);
            SalsaLogger.Info("Staged recovery.jsonlz4 as sessionstore.jsonlz4 to preserve open tabs.");
        }

        private static void RemoveStorageOriginCaches(string stageDirectory)
        {
            string storageDefault = Path.Combine(stageDirectory, "storage", "default");
            if (!Directory.Exists(storageDefault)) return;
            foreach (string originDirectory in Directory.GetDirectories(storageDefault))
            {
                string cacheDirectory = Path.Combine(originDirectory, "cache");
                if (Directory.Exists(cacheDirectory)) Directory.Delete(cacheDirectory, true);
            }
        }

        private static bool IsRemoteFileMissingError(Exception exception)
        {
            string message = exception == null ? string.Empty : exception.ToString().ToLowerInvariant();
            return message.Contains("not found") || message.Contains("doesn't exist") ||
                   message.Contains("does not exist") || message.Contains("no such file") ||
                   message.Contains("object not found");
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { SalsaLogger.Warn("Could not remove temporary file " + path + ": " + ex.Message); }
        }

        private static void OnSessionEnding(object sender, SessionEndingEventArgs e) => StartFinalBackup("Windows session ending");
        private static void OnProcessExit(object sender, EventArgs e) => StartFinalBackup("iNOW process exit");
        internal static void StartFinalBackup(string reason)
        {
            if (Interlocked.Exchange(ref finalBackupStarted, 1) != 0) return;
            SalsaLogger.Info("Starting final Waterfox backup: " + reason);
            Task.Run(async () =>
            {
                bool locked = false;
                try
                {
                    await FinalLock.WaitAsync().ConfigureAwait(false);
                    locked = true;
                    await SyncLock.WaitAsync().ConfigureAwait(false);
                    try { await BackupAsync(true, CancellationToken.None).ConfigureAwait(false); }
                    finally { SyncLock.Release(); }
                }
                catch (Exception ex) { SalsaLogger.Error("Final Waterfox backup failed: " + ex.Message); }
                finally { if (locked) FinalLock.Release(); }
            });
        }

        private static async Task RunRcloneAsync(System.Collections.Generic.IEnumerable<string> arguments, TimeSpan timeout, CancellationToken token)
        {
            var args = arguments.ToArray();
            SalsaLogger.Info("Running rclone " + string.Join(" ", args.Select(QuoteForLog)));
            try
            {
            using (var process = new Process())
            {
                process.StartInfo = new ProcessStartInfo
                {
                    FileName = rcloneExe,
                    Arguments = string.Join(" ", args.Select(QuoteArgument)),
                    WorkingDirectory = Path.GetDirectoryName(rcloneExe),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();
                process.OutputDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    AppendTail(stdout, e.Data);
                    SalsaLogger.Info("rclone stdout: " + e.Data);
                };
                process.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    AppendTail(stderr, e.Data);
                    SalsaLogger.Warn("rclone stderr: " + e.Data);
                };
                if (!process.Start()) throw new InvalidOperationException("Could not start rclone.");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                using (token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch { } }))
                {
                    Task exited = Task.Run(() => process.WaitForExit(), token);
                    Task completed = await Task.WhenAny(exited, Task.Delay(timeout, token)).ConfigureAwait(false);
                    if (completed != exited)
                    {
                        try { process.Kill(); } catch { }
                        try { process.WaitForExit(); } catch { }
                        throw new TimeoutException("rclone exceeded " + timeout + ".");
                    }
                }
                process.WaitForExit();
                if (process.ExitCode != 0)
                    throw new InvalidOperationException("rclone exited " + process.ExitCode + ". stderr: " + stderr);
            }
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("rclone command exception: " + ex);
                throw;
            }
        }

        private static void AppendTail(StringBuilder builder, string line)
        {
            lock (builder)
            {
                builder.AppendLine(line);
                if (builder.Length > 4000) builder.Remove(0, builder.Length - 4000);
            }
        }
        private static string QuoteArgument(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\\\"") + "\"";
        private static string QuoteForLog(string value) => value != null && value.Contains(" ") ? "\"" + value + "\"" : value;
    }

    /// <summary>Hidden window observes the session-ending broadcast without taking over the desktop.</summary>
    internal sealed class ShutdownSessionMessageWindow : Form
    {
        private const int WmQueryEndSession = 0x0011;
        private static int started;
        public static void Start()
        {
            if (Interlocked.Exchange(ref started, 1) != 0) return;
            var thread = new Thread(() =>
            {
                using (var form = new ShutdownSessionMessageWindow()) Application.Run(form);
            }) { IsBackground = false, Name = "iNOW session keepalive and shutdown listener" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        protected override void SetVisibleCore(bool value) { base.SetVisibleCore(false); }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmQueryEndSession) RcloneBrowserBackupService.StartFinalBackup("Shutdown Session broadcast");
            base.WndProc(ref m);
        }
    }
}
