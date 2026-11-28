using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace SaveSync.Core.Sync
{
    /// <summary>Times the steps of one sync for the log, e.g. "scan (3 files) 4 ms, cloud state 412 ms; total 0.9 s".</summary>
    internal sealed class StepTimer
    {
        private readonly Stopwatch total = Stopwatch.StartNew();
        private readonly Stopwatch step = Stopwatch.StartNew();
        private readonly StringBuilder steps = new StringBuilder();

        /// <summary>Ends the current step under this name and starts the next one.</summary>
        public void Done(string name)
        {
            if (steps.Length > 0)
            {
                steps.Append(", ");
            }

            steps.Append(name).Append(' ').Append(step.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)).Append(" ms");
            step.Restart();
        }

        public override string ToString()
        {
            return (steps.Length > 0 ? steps + "; " : string.Empty) +
                   "total " + (total.ElapsedMilliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " s";
        }
    }
}
