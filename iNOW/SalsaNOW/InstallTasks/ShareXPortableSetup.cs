using Newtonsoft.Json.Linq;
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace SalsaNOW
{
    internal static class ShareXPortableSetup
    {
        private const string LatestReleaseApi = "https://api.github.com/repos/ShareX/ShareX/releases/latest";
        private const string FallbackArchive = "https://github.com/ShareX/ShareX/releases/download/v22.5.0/ShareX-22.5.0-portable-x64.zip";

        public static async Task InstallAndLaunchAsync()
        {
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            string installDirectory = Path.Combine(downloads, "ShareX");
            string executable = Path.Combine(installDirectory, "ShareX.exe");
            string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
            string shortcutPath = Path.Combine(desktop, "ShareX.lnk");
            string archivePath = Path.Combine(Path.GetTempPath(), "ShareX-portable-x64.zip");

            try
            {
                Directory.CreateDirectory(installDirectory);
                if (!File.Exists(executable))
                {
                    string downloadUrl = await FindLatestPortableDownloadAsync().ConfigureAwait(false);
                    SalsaLogger.Info("ShareX portable download started from " + downloadUrl);
                    using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
                    using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(15) })
                    using (HttpResponseMessage response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        using (Stream source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var destination = new FileStream(archivePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                            await source.CopyToAsync(destination).ConfigureAwait(false);
                    }

                    ValidateArchivePaths(archivePath);
                    if (Directory.Exists(installDirectory))
                    {
                        foreach (string file in Directory.GetFiles(installDirectory)) File.Delete(file);
                        foreach (string directory in Directory.GetDirectories(installDirectory)) Directory.Delete(directory, true);
                    }
                    ZipFile.ExtractToDirectory(archivePath, installDirectory);
                    SalsaLogger.Info("ShareX portable archive extracted to " + installDirectory);
                }
                else
                {
                    SalsaLogger.Info("ShareX portable is already present; skipping download and extraction.");
                }

                TryDeleteFile(archivePath);
                string actualExecutable = File.Exists(executable)
                    ? executable
                    : Directory.GetFiles(installDirectory, "ShareX.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (string.IsNullOrEmpty(actualExecutable))
                    throw new FileNotFoundException("ShareX.exe was not found after portable extraction.");

                Directory.CreateDirectory(desktop);
                CreateShortcut(shortcutPath, actualExecutable);
                using (Process process = SteamDetach.StartClean(new ProcessStartInfo
                {
                    FileName = actualExecutable,
                    Arguments = "-silent",
                    WorkingDirectory = Path.GetDirectoryName(actualExecutable),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                }))
                {
                    if (process == null) throw new InvalidOperationException("Windows did not start ShareX.exe.");
                }
                SalsaLogger.Info("ShareX portable launched with -silent and ShareX.lnk was created on the Desktop.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("ShareX portable setup failed: " + ex.Message);
            }
            finally
            {
                TryDeleteFile(archivePath);
            }
        }

        private static async Task<string> FindLatestPortableDownloadAsync()
        {
            try
            {
                using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
                using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(2) })
                {
                    client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "iNOW");
                    using (HttpResponseMessage response = await client.GetAsync(LatestReleaseApi).ConfigureAwait(false))
                    {
                        response.EnsureSuccessStatusCode();
                        string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        JObject release = JObject.Parse(json);
                        JArray assets = release["assets"] as JArray;
                        JToken asset = assets == null ? null : assets.FirstOrDefault(item =>
                            ((string)item["name"] ?? string.Empty).EndsWith("-portable-x64.zip", StringComparison.OrdinalIgnoreCase) &&
                            !string.IsNullOrWhiteSpace((string)item["browser_download_url"]));
                        string url = asset == null ? null : (string)asset["browser_download_url"];
                        if (Uri.TryCreate(url, UriKind.Absolute, out Uri parsed) && parsed.Scheme == Uri.UriSchemeHttps)
                        {
                            SalsaLogger.Info("Resolved latest ShareX portable x64 release asset.");
                            return url;
                        }
                        throw new InvalidDataException("Latest ShareX release has no -portable-x64.zip asset.");
                    }
                }
            }
            catch (Exception ex)
            {
                SalsaLogger.Warn("Could not query the latest ShareX release; using v22.5.0 fallback: " + ex.Message);
                return FallbackArchive;
            }
        }

        private static void ValidateArchivePaths(string archivePath)
        {
            using (ZipArchive archive = ZipFile.OpenRead(archivePath))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    string normalized = entry.FullName.Replace('\\', '/');
                    if (Path.IsPathRooted(normalized) || normalized.StartsWith("/", StringComparison.Ordinal) ||
                        normalized.Split('/').Any(part => part == ".."))
                        throw new InvalidDataException("ShareX archive contains an unsafe path.");
                }
            }
        }

        private static void CreateShortcut(string shortcutPath, string executable)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new InvalidOperationException("Windows Script Host is unavailable; cannot create ShareX.lnk.");
            object shell = null;
            object shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                dynamic automation = shell;
                shortcut = automation.CreateShortcut(shortcutPath);
                dynamic link = shortcut;
                link.TargetPath = executable;
                link.WorkingDirectory = Path.GetDirectoryName(executable);
                link.Arguments = "-silent";
                link.Description = "ShareX Portable";
                link.Save();
            }
            finally
            {
                if (shortcut != null && System.Runtime.InteropServices.Marshal.IsComObject(shortcut))
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
                if (shell != null && System.Runtime.InteropServices.Marshal.IsComObject(shell))
                    System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
        }

        private static void TryDeleteFile(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { SalsaLogger.Warn("Could not delete ShareX temporary archive: " + ex.Message); }
        }
    }
}
