using System;
using System.IO;
using System.Threading;

namespace SpotSearch
{
    /// <summary>
    /// A small record of starts, index work and errors in %LOCALAPPDATA%\SpotSearch\spotsearch.log.
    /// Never throws. Above 512 KB the older half is dropped.
    /// </summary>
    public static class Log
    {
        private static readonly object Gate = new object();
        private const long MaxBytes = 512 * 1024;

        public static string FilePath { get { return Path.Combine(ConfigManager.DataDir, "spotsearch.log"); } }

        public static void Info(string message) { Write("     ", message); }

        public static void Error(string where, Exception ex)
        {
            Write("ERROR", where + ": " + (ex == null ? "(no details)" : ex.GetType().Name + ": " + ex.Message + Environment.NewLine + ex.StackTrace));
        }

        private static void Write(string level, string message)
        {
            try
            {
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + level + "  [" + Thread.CurrentThread.ManagedThreadId + "] " + message + Environment.NewLine;
                lock (Gate)
                {
                    string file = FilePath;
                    var fi = new FileInfo(file);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        string all = File.ReadAllText(file);
                        int cut = all.IndexOf('\n', all.Length / 2);
                        File.WriteAllText(file, "(older entries removed)" + Environment.NewLine + (cut > 0 ? all.Substring(cut + 1) : string.Empty));
                    }
                    File.AppendAllText(file, line);
                }
            }
            catch { }
        }

        /// <summary>Runs a background callback so an error is logged instead of closing the app.</summary>
        public static void Guard(string where, Action action)
        {
            try { action(); }
            catch (Exception ex) { Error(where, ex); }
        }
    }
}
