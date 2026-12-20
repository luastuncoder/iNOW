using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading.Tasks;

namespace SalsaNOW
{
    /// <summary>
    /// Installs Lively into the configured application directory, keeps the selected MP4 beside it, and
    /// reapplies it each launch through Lively's documented CLI. Cross-session retention depends on the drive.
    /// </summary>
    internal static class LivelyWallpaperInstaller
    {
        private const string LivelySetupUrl = "https://github.com/lively-community/lively/releases/download/v2.2.1.0/lively_setup_x86_full_v2210.exe";
        private const string WallpaperUrl = "https://cdn.livelywallpaper.app/wallpapers/cosmic-black-hole-space/download.mp4";
        // SHA-256 published by GitHub's release metadata for the official v2.2.1.0 installer.
        private const string LivelySetupSha256 = "98f4e96bb8e2c416384eeaf48016eadaea9dce8263b8d212052775ebcf2d7e34";

        public static async Task InstallAndApplyAsync(string globalDirectory)
        {
            string root = Path.Combine(globalDirectory, "Wallpapers", "Lively");
            string wallpaperPath = Path.Combine(root, "cosmic-black-hole-space.mp4");
            string livelyExe = Path.Combine(root, "Lively.exe");
            string setupPath = Path.Combine(root, "lively_setup_x86_full_v2210.exe");

            Directory.CreateDirectory(root);

            if (!File.Exists(wallpaperPath) || new FileInfo(wallpaperPath).Length == 0)
            {
                Log(globalDirectory, "Downloading the requested Cosmic Black Hole wallpaper...");
                await DownloadAsync(WallpaperUrl, wallpaperPath);
            }
            if (!LooksLikeMp4(wallpaperPath))
                throw new InvalidDataException("The downloaded wallpaper is not an MP4 file; it will not be passed to Lively.");

            if (!File.Exists(livelyExe))
            {
                if (!File.Exists(setupPath) || new FileInfo(setupPath).Length == 0)
                {
                    Log(globalDirectory, "Downloading the official Lively Wallpaper 2.2.1.0 installer...");
                    await DownloadAsync(LivelySetupUrl, setupPath);
                }

                string actualHash = ComputeSha256(setupPath);
                if (!string.Equals(actualHash, LivelySetupSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(setupPath);
                    throw new InvalidDataException("The Lively installer did not match the official GitHub release SHA-256; refusing to run it.");
                }

                Log(globalDirectory, "Installing Lively as the current user into the configured data directory...");
                var start = new ProcessStartInfo
                {
                    FileName = setupPath,
                    Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /DIR=" + Quote(root),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = root
                };

                using (Process installer = Process.Start(start))
                {
                    if (installer == null)
                        throw new InvalidOperationException("Windows did not start the Lively installer.");
                    bool finished = await Task.Run(() => installer.WaitForExit(5 * 60 * 1000));
                    if (!finished)
                    {
                        try { installer.Kill(); } catch { }
                        throw new TimeoutException("Lively setup did not finish within five minutes.");
                    }
                    if (installer.ExitCode != 0)
                        throw new InvalidOperationException("Lively setup exited with code " + installer.ExitCode + ". It may require an interactive/admin install in this environment.");
                }

                // Inno Setup may place Lively in the selected directory or in the current user's AppData.
                if (!File.Exists(livelyExe))
                {
                    string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    string[] candidates =
                    {
                        Path.Combine(localAppData, "Programs", "Lively Wallpaper", "Lively.exe"),
                        Path.Combine(localAppData, "Lively Wallpaper", "Lively.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Lively Wallpaper", "Lively.exe"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Lively Wallpaper", "Lively.exe")
                    };
                    foreach (string candidate in candidates)
                    {
                        if (!File.Exists(candidate)) continue;
                        livelyExe = candidate;
                        break;
                    }
                }

                if (!File.Exists(livelyExe))
                    throw new FileNotFoundException("Lively setup completed, but Lively.exe was not found. The installer may not support a non-admin per-user install here.");

                TryDelete(setupPath);
            }

            // Starting Lively first allows the documented CLI command to be delivered to its running instance.
            Process.Start(new ProcessStartInfo
            {
                FileName = livelyExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(livelyExe)
            });
            await Task.Delay(TimeSpan.FromSeconds(8));
            Process.Start(new ProcessStartInfo
            {
                FileName = livelyExe,
                Arguments = "setwp --file " + Quote(wallpaperPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(livelyExe)
            });
            Log(globalDirectory, "Requested Lively to apply the persistent Cosmic Black Hole video wallpaper.");
        }

        private static async Task DownloadAsync(string url, string path)
        {
            string partialPath = path + ".download";
            TryDelete(partialPath);
            try
            {
                using (var client = new WebClient())
                    await client.DownloadFileTaskAsync(new Uri(url), partialPath);
                if (!File.Exists(partialPath) || new FileInfo(partialPath).Length == 0)
                    throw new InvalidDataException("The download was empty.");
                if (File.Exists(path)) File.Delete(path);
                File.Move(partialPath, path);
            }
            catch
            {
                TryDelete(partialPath);
                throw;
            }
        }

        private static bool LooksLikeMp4(string path)
        {
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    if (stream.Length < 12) return false;
                    stream.Position = 4;
                    byte[] marker = new byte[4];
                    return stream.Read(marker, 0, marker.Length) == marker.Length
                        && marker[0] == (byte)'f' && marker[1] == (byte)'t'
                        && marker[2] == (byte)'y' && marker[3] == (byte)'p';
                }
            }
            catch { return false; }
        }

        private static string ComputeSha256(string path)
        {
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                byte[] hash = sha.ComputeHash(stream);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static string Quote(string value)
        {
            return "\"" + value.Replace("\"", "\\\"") + "\"";
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void Log(string globalDirectory, string message)
        {
            try
            {
                string log = Path.Combine(globalDirectory, "DevTools", "devtools.log");
                Directory.CreateDirectory(Path.GetDirectoryName(log));
                File.AppendAllText(log, "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] Lively wallpaper: " + message + Environment.NewLine);
            }
            catch { }
        }
    }
}
