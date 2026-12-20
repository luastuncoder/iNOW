using Google.Apis.Auth.OAuth2;
using Google.Apis.Drive.v3;
using Google.Apis.Drive.v3.Data;
using Google.Apis.Services;
using Google.Apis.Util.Store;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace SalsaNOW
{
    /// <summary>
    /// Session-scoped Google Drive backup. User data is archived and encrypted locally before upload;
    /// OAuth tokens and backup passwords are held only in the transient session.
    /// </summary>
    internal sealed class DriveBackupService
    {
        private const string BackupFolderName = "iNOW Backups";
        private const string SnapshotPrefix = "iNOW-snapshot-";
        private const int RetainedSnapshots = 20;
        private const int PollMinutes = 5;
        private const string Magic = "INOWENC1";

        private readonly DriveService _drive;
        private readonly string _globalDirectory;
        private readonly string _tempDirectory;
        private readonly string _passphrase;
        private readonly string _folderId;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private readonly SemaphoreSlim _snapshotGate = new SemaphoreSlim(1, 1);
        private string _lastFingerprint;

        private DriveBackupService(DriveService drive, string globalDirectory, string folderId, string passphrase)
        {
            _drive = drive;
            _globalDirectory = globalDirectory;
            _folderId = folderId;
            _passphrase = passphrase;
            _tempDirectory = Path.Combine(Path.GetTempPath(), "iNOW", "DriveBackup");
            Directory.CreateDirectory(_tempDirectory);
        }

        public static async Task<DriveBackupService> StartAsync(string globalDirectory)
        {
            string credentialsPath = ResolveCredentialsPath(globalDirectory);
            if (credentialsPath == null)
            {
                using (var dialog = new OpenFileDialog())
                {
                    dialog.Title = "Choose the Google OAuth credentials.json file for iNOW";
                    dialog.Filter = "Google OAuth client credentials (credentials.json)|credentials.json|JSON files (*.json)|*.json";
                    dialog.CheckFileExists = true;
                    if (dialog.ShowDialog() != DialogResult.OK)
                        throw new OperationCanceledException("Google Drive authentication was cancelled.");
                    credentialsPath = dialog.FileName;
                }
            }

            GoogleClientSecrets clientSecrets;
            using (var stream = new FileStream(credentialsPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                clientSecrets = GoogleClientSecrets.FromStream(stream);

            // The token cache is deliberately under TEMP, not the repository or persistent profile. With a
            // reset-each-session cloud desktop the user authorizes again next session instead of shipping a token.
            string tokenCache = Path.Combine(Path.GetTempPath(), "iNOW", "DriveOAuth");
            var credential = await GoogleWebAuthorizationBroker.AuthorizeAsync(
                clientSecrets.Secrets,
                new[] { DriveService.Scope.DriveFile },
                "iNOW user",
                CancellationToken.None,
                new FileDataStore(tokenCache, true));

            var drive = new DriveService(new BaseClientService.Initializer
            {
                HttpClientInitializer = credential,
                ApplicationName = "iNOW"
            });

            string folderId = await GetOrCreateBackupFolderAsync(drive);
            string passphrase = PromptPassphrase();
            if (string.IsNullOrWhiteSpace(passphrase))
                throw new OperationCanceledException("Backup encryption was cancelled.");

            var service = new DriveBackupService(drive, globalDirectory, folderId, passphrase);
            await service.RestoreLatestAsync();
            service._lastFingerprint = Fingerprint(service.DataRoots());
            // The custom Start-menu action ultimately ends the Windows session. Listen for the OS
            // session-ending notification and flush a final snapshot while the session's short
            // shutdown grace period is still available.
            SystemEvents.SessionEnding += service.OnSessionEnding;
            _ = Task.Run(() => service.BackupLoopAsync(service._stop.Token));
            SalsaLogger.Info("Encrypted Google Drive backup is active for this session.");
            return service;
        }

        private static string ResolveCredentialsPath(string globalDirectory)
        {
            string[] candidates =
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "credentials.json"),
                Path.Combine(globalDirectory, "DriveAuth", "credentials.json"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "credentials.json")
            };
            return candidates.FirstOrDefault(System.IO.File.Exists);
        }

        private static async Task<string> GetOrCreateBackupFolderAsync(DriveService drive)
        {
            var list = drive.Files.List();
            list.Q = "name = '" + BackupFolderName + "' and mimeType = 'application/vnd.google-apps.folder' and trashed = false";
            list.Spaces = "drive";
            list.Fields = "files(id,name)";
            var found = await list.ExecuteAsync();
            DriveFile folder = found.Files == null ? null : found.Files.FirstOrDefault();
            if (folder != null) return folder.Id;

            var metadata = new DriveFile
            {
                Name = BackupFolderName,
                MimeType = "application/vnd.google-apps.folder"
            };
            var create = drive.Files.Create(metadata);
            create.Fields = "id,name";
            return (await create.ExecuteAsync()).Id;
        }

        private IEnumerable<string> DataRoots()
        {
            return new[]
            {
                Path.Combine(_globalDirectory, "Game Saves"),
                Path.Combine(_globalDirectory, "Browser Data")
            };
        }

        private async Task RestoreLatestAsync()
        {
            var list = _drive.Files.List();
            list.Q = "'" + _folderId + "' in parents and name contains '" + SnapshotPrefix + "' and trashed = false";
            list.Spaces = "drive";
            list.OrderBy = "createdTime desc";
            list.PageSize = 100;
            list.Fields = "files(id,name,createdTime,size)";
            var response = await list.ExecuteAsync();
            DriveFile latest = response.Files == null ? null : response.Files.FirstOrDefault();
            if (latest == null)
            {
                SalsaLogger.Info("No prior iNOW Drive snapshot; this session will create the first one.");
                return;
            }

            string encrypted = Path.Combine(_tempDirectory, "restore.inowenc");
            string zip = Path.Combine(_tempDirectory, "restore.zip");
            string extracted = Path.Combine(_tempDirectory, "restore");
            try
            {
                Directory.CreateDirectory(_tempDirectory);
                using (var output = new FileStream(encrypted, FileMode.Create, FileAccess.Write, FileShare.None))
                    await _drive.Files.Get(latest.Id).DownloadAsync(output);
                DecryptFile(encrypted, zip, _passphrase);
                DeleteDirectory(extracted);
                Directory.CreateDirectory(extracted);
                ZipFile.ExtractToDirectory(zip, extracted);

                // Only restore the two known iNOW data roots; archive paths never choose arbitrary destinations.
                foreach (string name in new[] { "Game Saves", "Browser Data" })
                {
                    string source = Path.Combine(extracted, name);
                    string destination = Path.Combine(_globalDirectory, name);
                    if (Directory.Exists(source)) CopyDirectory(source, destination, overwrite: true);
                }
                SalsaLogger.Info("Restored iNOW snapshot " + latest.Name + " from Google Drive.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Could not restore the latest iNOW Drive snapshot: " + ex.Message);
            }
            finally
            {
                TryDelete(encrypted); TryDelete(zip); DeleteDirectory(extracted);
            }
        }

        private async Task BackupLoopAsync(CancellationToken token)
        {
            bool firstPass = true;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!firstPass) await Task.Delay(TimeSpan.FromMinutes(PollMinutes), token);
                    firstPass = false;
                    string fingerprint = Fingerprint(DataRoots());
                    if (fingerprint == _lastFingerprint) continue;
                    await CreateAndUploadSnapshotAsync(token);
                    _lastFingerprint = Fingerprint(DataRoots());
                }
                catch (TaskCanceledException) { break; }
                catch (Exception ex) { SalsaLogger.Error("Google Drive backup cycle failed: " + ex.Message); }
            }
        }

        private async Task CreateAndUploadSnapshotAsync(CancellationToken token)
        {
            await _snapshotGate.WaitAsync(token);
            try { await CreateAndUploadSnapshotCoreAsync(token); }
            finally { _snapshotGate.Release(); }
        }

        private async Task CreateAndUploadSnapshotCoreAsync(CancellationToken token)
        {
            string stage = Path.Combine(_tempDirectory, "stage");
            string zip = Path.Combine(_tempDirectory, "snapshot.zip");
            string encrypted = Path.Combine(_tempDirectory, "snapshot.inowenc");
            DeleteDirectory(stage); TryDelete(zip); TryDelete(encrypted);
            Directory.CreateDirectory(stage);

            foreach (string name in new[] { "Game Saves", "Browser Data" })
            {
                string source = Path.Combine(_globalDirectory, name);
                if (Directory.Exists(source)) CopyDirectory(source, Path.Combine(stage, name), overwrite: true);
            }

            if (!Directory.GetFiles(stage, "*", SearchOption.AllDirectories).Any())
            {
                SalsaLogger.Info("No game-save or browser-profile files to back up yet.");
                return;
            }

            ZipFile.CreateFromDirectory(stage, zip, CompressionLevel.Optimal, includeBaseDirectory: false);
            EncryptFile(zip, encrypted, _passphrase);
            string snapshotName = SnapshotPrefix + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".inowenc";
            using (var input = new FileStream(encrypted, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var metadata = new DriveFile
                {
                    Name = snapshotName,
                    MimeType = "application/octet-stream",
                    Parents = new List<string> { _folderId }
                };
                var upload = _drive.Files.Create(metadata, input, "application/octet-stream");
                upload.Fields = "id,name,createdTime,size";
                await upload.UploadAsync();
                if (upload.ResponseBody == null)
                    throw new IOException("Google Drive did not confirm the snapshot upload.");
            }

            SalsaLogger.Info("Uploaded encrypted iNOW snapshot " + snapshotName + ".");
            await PruneOldSnapshotsAsync();
            TryDelete(zip); TryDelete(encrypted); DeleteDirectory(stage);
        }

        private void OnSessionEnding(object sender, SessionEndingEventArgs e)
        {
            try
            {
                SalsaLogger.Info("Windows session ending detected; flushing a final Google Drive snapshot.");
                Task flush = Task.Run(async () =>
                {
                    string current = Fingerprint(DataRoots());
                    if (current != _lastFingerprint)
                    {
                        await CreateAndUploadSnapshotAsync(CancellationToken.None);
                        _lastFingerprint = Fingerprint(DataRoots());
                    }
                });
                // The GFN shell's shutdown action has a short grace interval. Wait for a bounded period;
                // never cancel the user's shutdown indefinitely if the network or upload is slow.
                if (!flush.Wait(TimeSpan.FromSeconds(12)))
                    SalsaLogger.Warn("Final Drive backup did not finish within the shutdown grace window.");
            }
            catch (Exception ex)
            {
                SalsaLogger.Error("Final Drive backup on session end failed: " + ex.GetBaseException().Message);
            }
        }

        private async Task PruneOldSnapshotsAsync()
        {
            var list = _drive.Files.List();
            list.Q = "'" + _folderId + "' in parents and name contains '" + SnapshotPrefix + "' and trashed = false";
            list.Spaces = "drive";
            list.OrderBy = "createdTime desc";
            list.PageSize = 100;
            list.Fields = "files(id,name,createdTime)";
            var response = await list.ExecuteAsync();
            foreach (DriveFile old in (response.Files ?? new List<DriveFile>()).Skip(RetainedSnapshots))
                await _drive.Files.Delete(old.Id).ExecuteAsync();
        }

        private static string Fingerprint(IEnumerable<string> roots)
        {
            using (var sha = SHA256.Create())
            {
                foreach (string root in roots)
                {
                    if (!Directory.Exists(root)) continue;
                    foreach (string file in GetFilesNoLinks(root).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    {
                        var info = new FileInfo(file);
                        byte[] data = Encoding.UTF8.GetBytes(file.Substring(root.Length) + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks + "\n");
                        sha.TransformBlock(data, 0, data.Length, data, 0);
                    }
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "");
            }
        }

        private static IEnumerable<string> GetFilesNoLinks(string root)
        {
            var results = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                foreach (string entry in Directory.GetFileSystemEntries(directory))
                {
                    FileAttributes attributes = System.IO.File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    else results.Add(entry);
                }
            }
            return results;
        }

        private static void CopyDirectory(string source, string destination, bool overwrite)
        {
            Directory.CreateDirectory(destination);
            foreach (string entry in Directory.GetFileSystemEntries(source))
            {
                FileAttributes attributes = System.IO.File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                string target = Path.Combine(destination, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                    CopyDirectory(entry, target, overwrite);
                else
                    System.IO.File.Copy(entry, target, overwrite);
            }
        }

        private static void EncryptFile(string input, string output, string passphrase)
        {
            byte[] salt = RandomBytes(16), iv = RandomBytes(16);
            byte[] header = Encoding.ASCII.GetBytes(Magic).Concat(salt).Concat(iv).ToArray();
            byte[] keyMaterial;
            using (var derive = new Rfc2898DeriveBytes(passphrase, salt, 250000)) keyMaterial = derive.GetBytes(64);
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                aes.Key = keyMaterial.Take(32).ToArray(); aes.IV = iv;
                using (var outStream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    outStream.Write(header, 0, header.Length);
                    using (var crypto = new CryptoStream(outStream, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
                    using (var inStream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
                        inStream.CopyTo(crypto);
                    outStream.Flush();
                }
            }
            using (var stream = new FileStream(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            using (var hmac = new HMACSHA256(keyMaterial.Skip(32).Take(32).ToArray()))
            {
                byte[] buffer = new byte[1024 * 1024]; int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hmac.TransformBlock(buffer, 0, read, buffer, 0);
                hmac.TransformFinalBlock(new byte[0], 0, 0);
                stream.Position = stream.Length;
                stream.Write(hmac.Hash, 0, hmac.Hash.Length);
            }
        }

        private static void DecryptFile(string input, string output, string passphrase)
        {
            long length = new FileInfo(input).Length;
            if (length < 8 + 16 + 16 + 16 + 32) throw new InvalidDataException("Encrypted backup is too short.");
            byte[] header = new byte[40];
            byte[] suppliedMac = new byte[32];
            using (var stream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                stream.Read(header, 0, header.Length);
                stream.Position = length - suppliedMac.Length;
                stream.Read(suppliedMac, 0, suppliedMac.Length);
            }
            if (Encoding.ASCII.GetString(header, 0, 8) != Magic) throw new InvalidDataException("Unknown backup format.");
            byte[] salt = header.Skip(8).Take(16).ToArray();
            byte[] iv = header.Skip(24).Take(16).ToArray();
            byte[] keyMaterial;
            using (var derive = new Rfc2898DeriveBytes(passphrase, salt, 250000)) keyMaterial = derive.GetBytes(64);
            byte[] actualMac;
            using (var stream = new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var hmac = new HMACSHA256(keyMaterial.Skip(32).Take(32).ToArray()))
            {
                long remaining = length - 32; byte[] buffer = new byte[1024 * 1024]; int read;
                while (remaining > 0 && (read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining))) > 0)
                {
                    hmac.TransformBlock(buffer, 0, read, buffer, 0); remaining -= read;
                }
                hmac.TransformFinalBlock(new byte[0], 0, 0); actualMac = hmac.Hash;
            }
            if (!FixedTimeEquals(actualMac, suppliedMac)) throw new CryptographicException("Backup password or integrity check failed.");

            using (var aes = Aes.Create())
            {
                aes.KeySize = 256; aes.Mode = CipherMode.CBC; aes.Padding = PaddingMode.PKCS7;
                aes.Key = keyMaterial.Take(32).ToArray(); aes.IV = iv;
                using (var source = new LimitedReadStream(new FileStream(input, FileMode.Open, FileAccess.Read, FileShare.Read), 40, length - 40 - 32))
                using (var crypto = new CryptoStream(source, aes.CreateDecryptor(), CryptoStreamMode.Read))
                using (var dest = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
                    crypto.CopyTo(dest);
            }
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0; for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static byte[] RandomBytes(int count)
        {
            byte[] value = new byte[count]; using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(value); return value;
        }

        private static string PromptPassphrase()
        {
            string result = null;
            using (var form = new Form())
            using (var label = new System.Windows.Forms.Label())
            using (var input = new TextBox())
            using (var ok = new Button())
            using (var cancel = new Button())
            {
                form.Text = "iNOW encrypted Drive backup"; form.Width = 480; form.Height = 165;
                form.FormBorderStyle = FormBorderStyle.FixedDialog; form.StartPosition = FormStartPosition.CenterScreen;
                form.MinimizeBox = false; form.MaximizeBox = false; form.ShowInTaskbar = true;
                label.Text = "Enter your backup passphrase (same one each session):"; label.Left = 14; label.Top = 16; label.Width = 435;
                input.Left = 14; input.Top = 43; input.Width = 435; input.UseSystemPasswordChar = true;
                ok.Text = "Continue"; ok.Left = 274; ok.Top = 78; ok.DialogResult = DialogResult.OK;
                cancel.Text = "Cancel"; cancel.Left = 364; cancel.Top = 78; cancel.DialogResult = DialogResult.Cancel;
                form.Controls.Add(label); form.Controls.Add(input); form.Controls.Add(ok); form.Controls.Add(cancel);
                form.AcceptButton = ok; form.CancelButton = cancel;
                if (form.ShowDialog() == DialogResult.OK) result = input.Text;
            }
            return result;
        }

        private static void DeleteDirectory(string path)
        {
            try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
        }
        private static void TryDelete(string path)
        {
            try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); } catch { }
        }

        private sealed class LimitedReadStream : Stream
        {
            private readonly Stream _inner; private long _remaining;
            public LimitedReadStream(Stream inner, long offset, long length) { _inner = inner; _inner.Position = offset; _remaining = length; }
            public override int Read(byte[] buffer, int offset, int count) { if (_remaining <= 0) return 0; int read = _inner.Read(buffer, offset, (int)Math.Min(count, _remaining)); _remaining -= read; return read; }
            public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
            public override long Length { get { return _remaining; } } public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); } public override void SetLength(long value) { throw new NotSupportedException(); } public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
            protected override void Dispose(bool disposing) { if (disposing) _inner.Dispose(); base.Dispose(disposing); }
        }
    }
}
