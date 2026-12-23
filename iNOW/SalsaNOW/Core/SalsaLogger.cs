using System;
using System.IO;
using System.Net;
using System.Windows.Forms;
using System.Threading;

namespace SalsaNOW
{
    internal static class SalsaLogger
    {
        private static string _logFilePath;
        private static string _desktopDebugLogPath;
        private static string _tempDebugLogPath;
        private static readonly object FileLock = new object();

        // Initializes the local log file in the global directory
        public static void Initialize(string globalDirectory)
        {
            _logFilePath = Path.Combine(globalDirectory, "SalsaNOW.log");
            try
            {
                File.WriteAllText(_logFilePath, $"--- SalsaNOW Session Log [{DateTime.Now:yyyy-MM-dd HH:mm:ss}] ---\n");
            }
            catch { }
        }

        public static void InitializeDebugLogs()
        {
            string desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop");
            _desktopDebugLogPath = Path.Combine(desktop, "iNOW.log");
            _tempDebugLogPath = Path.Combine(Path.GetTempPath(), "iNOW.log");
            AppendDebugLine("iNOW debug log initialized");
        }

        public static void Info(string message) => Write("[+]", message, ConsoleColor.Gray);
        public static void Warn(string message) => Write("[!]", message, ConsoleColor.Yellow);
        public static void Error(string message) => Write("[ERR]", message, ConsoleColor.Red);

        // Steam-related info, shown in Steam's light blue (closest console color to #66C0F4)
        public static void Steam(string message) => Write("[+]", message, ConsoleColor.Cyan);

        // Outputs formatted messages to the console and appends them to the local log file
        private static void Write(string prefix, string message, ConsoleColor color)
        {
            try
            {
                var original = Console.ForegroundColor;
                Console.ForegroundColor = color;
                Console.WriteLine($"{prefix} {message}");
                Console.ForegroundColor = original;
            }
            catch { }

            string line = $"[{DateTime.Now:HH:mm:ss}] {prefix} {message}{Environment.NewLine}";
            lock (FileLock)
            {
                if (!string.IsNullOrEmpty(_logFilePath))
                {
                    try { File.AppendAllText(_logFilePath, line); }
                    catch { }
                }
                AppendDebugLineLocked(prefix + " " + message);
            }
        }

        private static void AppendDebugLine(string message)
        {
            lock (FileLock) AppendDebugLineLocked(message);
        }

        private static void AppendDebugLineLocked(string message)
        {
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
            if (!string.IsNullOrEmpty(_desktopDebugLogPath))
            {
                try
                {
                    string directory = Path.GetDirectoryName(_desktopDebugLogPath);
                    if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
                    File.AppendAllText(_desktopDebugLogPath, line);
                }
                catch { }
            }
            if (!string.IsNullOrEmpty(_tempDebugLogPath))
            {
                try { File.AppendAllText(_tempDebugLogPath, line); }
                catch { }
            }
        }

        // Uploads crash logs to paste.rs upon fatal exceptions
        public static void UploadLogAndShowError(string fatalErrorMessage)
        {
            // Ensure the fatal error is written to the console and local log
            Error(fatalErrorMessage);

            var crashThread = new Thread(() =>
            {
                string pasteUrl = "Could not be uploaded.";
                try
                {
                    // 1. Construct the crash report payload
                    string logContent = $"--- SalsaNOW CRASH REPORT ---\nTime: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\nError: {fatalErrorMessage}\n\n";
                    
                    if (!string.IsNullOrEmpty(_logFilePath) && File.Exists(_logFilePath))
                    {
                        logContent += "--- LOG HISTORY ---\n" + File.ReadAllText(_logFilePath);
                    }

                    // 2. Upload to paste.rs
                    using (var wc = new WebClient())
                    {
                        // Adding a User-Agent is necessary to prevent the API from blocking the request as spam
                        wc.Headers.Add("User-Agent", "SalsaNOW-CrashReporter");
                        wc.Headers.Add("Content-Type", "text/plain");
                        pasteUrl = wc.UploadString("https://paste.rs/", "POST", logContent).Trim();
                    }
                }
                catch { }

                // Display the fatal error and the crash log link to the user
                string msg = $"SalsaNOW just crashed!\n\nError:\n{fatalErrorMessage}\n\nPlease send this Crashlog to the SalsaNOW Devs:\n{pasteUrl}";
                MessageBox.Show(msg, "SalsaNOW - Fatal Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                
            });
            
            crashThread.SetApartmentState(ApartmentState.STA);
            crashThread.Start();
            crashThread.Join(); // Pauses the execution here until the user closes the popup
        }
    }
}