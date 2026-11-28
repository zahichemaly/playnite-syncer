using Playnite.SDK;
using System;
using System.IO;
using System.Threading;
using System.Windows;

namespace SaveSync.Spike
{
    /// <summary>
    /// Phase 0 log: every line records the time (ms), thread ID, whether it is Playnite's UI thread,
    /// and the thread's apartment. Written to Playnite's log and to phase0.log in the plugin data folder.
    /// </summary>
    internal static class PhaseLog
    {
        private static readonly ILogger logger = LogManager.GetLogger();
        private static readonly object gate = new object();

        public static string FilePath { get; private set; }

        public static void Init(string directory)
        {
            Directory.CreateDirectory(directory);
            FilePath = Path.Combine(directory, "phase0.log");
        }

        public static void Write(string message)
        {
            var thread = Thread.CurrentThread;
            var line = string.Format(
                "{0:yyyy-MM-dd HH:mm:ss.fff} [T{1} {2} {3}] {4}",
                DateTime.Now,
                thread.ManagedThreadId,
                IsUiThread() ? "UI" : "bg",
                thread.GetApartmentState(),
                message);

            logger.Info("[Phase0] " + message);

            if (FilePath == null)
            {
                return;
            }

            lock (gate)
            {
                try
                {
                    File.AppendAllText(FilePath, line + Environment.NewLine);
                }
                catch (Exception e)
                {
                    logger.Warn(e, "Couldn't write the Phase 0 log.");
                }
            }
        }

        private static bool IsUiThread()
        {
            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                return dispatcher != null && dispatcher.CheckAccess();
            }
            catch
            {
                return false;
            }
        }
    }
}
