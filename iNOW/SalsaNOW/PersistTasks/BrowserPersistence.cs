using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace SalsaNOW
{
    /// <summary>
    /// Redirects common browser profile roots to iNOW's configured data directory. When that directory
    /// survives GFN session resets, this carries cookies, bookmarks, history, extensions, settings, and
    /// other profile data between cloud sessions.
    /// </summary>
    internal static class BrowserPersistence
    {
        private sealed class Profile
        {
            public string Name;
            public string Path;

            public Profile(string name, string path) { Name = name; Path = path; }
        }

        public static Task SetupAsync(string globalDirectory)
        {
            return Task.Run(() => Setup(globalDirectory));
        }

        private static void Setup(string globalDirectory)
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dataRoot = Path.Combine(globalDirectory, "Browser Data");

            var profiles = new List<Profile>
            {
                new Profile("Chrome", Path.Combine(local, "Google", "Chrome", "User Data")),
                new Profile("Edge", Path.Combine(local, "Microsoft", "Edge", "User Data")),
                new Profile("Brave", Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data")),
                new Profile("Vivaldi", Path.Combine(local, "Vivaldi", "User Data")),
                new Profile("Yandex", Path.Combine(local, "Yandex", "YandexBrowser", "User Data")),
                new Profile("Opera Stable", Path.Combine(roaming, "Opera Software", "Opera Stable")),
                new Profile("Opera GX", Path.Combine(roaming, "Opera Software", "Opera GX Stable")),
                new Profile("Firefox", Path.Combine(roaming, "Mozilla", "Firefox", "Profiles")),
                new Profile("Waterfox", Path.Combine(roaming, "Waterfox", "Profiles")),
                new Profile("Floorp", Path.Combine(roaming, "Floorp", "Profiles"))
            };

            foreach (Profile profile in profiles)
            {
                try
                {
                    PersistProfile(profile, Path.Combine(dataRoot, SafeFolderName(profile.Name)));
                }
                catch (Exception ex)
                {
                    SalsaLogger.Error("Browser persistence failed for " + profile.Name + ": " + ex.Message);
                }
            }
        }

        private static void PersistProfile(Profile profile, string persistentPath)
        {
            string source = profile.Path;
            if (string.IsNullOrWhiteSpace(source))
                return;
            if (IsBrowserRunning(profile.Name))
            {
                SalsaLogger.Info("Browser is running; leaving its profile untouched this session: " + profile.Name);
                return;
            }

            string parent = Path.GetDirectoryName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(parent))
                throw new InvalidOperationException("Could not determine profile parent directory.");
            Directory.CreateDirectory(parent);
            if (!Directory.Exists(source)) Directory.CreateDirectory(source);

            DirectoryInfo sourceInfo = new DirectoryInfo(source);
            if ((sourceInfo.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                SalsaLogger.Info("Browser profile already uses a junction; leaving it alone: " + profile.Name);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(persistentPath));

            // The persistent copy wins when it already exists. Copy previously unseen files (for example a
            // profile created just before this hook ran) without replacing saved cookies/databases/settings.
            bool existed = Directory.Exists(persistentPath);
            if (!existed)
                Directory.CreateDirectory(persistentPath);
            CopyMissingFiles(source, persistentPath);

            // A junction must occupy the original path. Rename first so the user's local profile is recoverable
            // if Windows refuses to create the junction; only delete the renamed copy after success.
            string holding = source + ".inow-local-copy";
            if (Directory.Exists(holding))
                throw new IOException("A previous local profile copy already exists: " + holding);
            Directory.Move(source, holding);

            try
            {
                using (var process = SteamDetach.StartClean(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = "/c mklink /J " + Quote(source) + " " + Quote(persistentPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
                }))
                {
                    process?.WaitForExit();
                    if (process == null || process.ExitCode != 0 || !Directory.Exists(source))
                        throw new IOException("Windows could not create the browser profile junction.");
                }

                // The old folder is now safely copied into persistent storage and linked. Do not retain duplicate
                // browser caches on the transient drive.
                Directory.Delete(holding, true);
                SalsaLogger.Info("Browser profile now persists across sessions: " + profile.Name + " -> " + persistentPath);
            }
            catch
            {
                // Restore the original local profile if junction creation failed. Preserve both copies if an
                // unexpected path exists instead of deleting user data.
                if (!Directory.Exists(source) && Directory.Exists(holding))
                    Directory.Move(holding, source);
                throw;
            }
        }

        private static void CopyMissingFiles(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string entry in Directory.GetFileSystemEntries(source))
            {
                FileAttributes attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    continue;

                string target = Path.Combine(destination, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                    CopyMissingFiles(entry, target);
                else if (!File.Exists(target))
                    File.Copy(entry, target);
            }
        }

        private static bool IsBrowserRunning(string name)
        {
            string processName;
            switch (name)
            {
                case "Chrome": processName = "chrome"; break;
                case "Edge": processName = "msedge"; break;
                case "Brave": processName = "brave"; break;
                case "Vivaldi": processName = "vivaldi"; break;
                case "Yandex": processName = "browser"; break;
                case "Opera Stable":
                case "Opera GX": processName = "opera"; break;
                case "Firefox": processName = "firefox"; break;
                case "Waterfox": processName = "waterfox"; break;
                case "Floorp": processName = "floorp"; break;
                default: return false;
            }

            try { return System.Diagnostics.Process.GetProcessesByName(processName).Length > 0; }
            catch { return false; }
        }

        private static string SafeFolderName(string value)
        {
            foreach (char invalid in Path.GetInvalidFileNameChars()) value = value.Replace(invalid, '_');
            return value;
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }
    }
}
