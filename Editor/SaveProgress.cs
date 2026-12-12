using System;
using System.Diagnostics;
using System.Globalization;

namespace Ngon.Recorder
{
    /// <summary>
    /// How far a save has come, from ffmpeg's -progress lines: they come in on a reader thread, and the main thread
    /// reads the result. ffmpeg reports about every half second while it writes the picture and sound. Its last step,
    /// +faststart moving the file's index to its front, reports nothing, so the save counts as finishing the file once
    /// the writing has reached the end at the pace of the last reports, or once the reports stop coming.
    /// </summary>
    internal sealed class SaveProgress
    {
        private const double QuietSeconds = 1.2;
        private const double EndSlackSeconds = 0.1;

        private readonly double totalSeconds;
        private readonly object gate = new object();

        // Under the gate: the last report's time written (microseconds, -1 before one), when it came, and the pace
        // between the last two reports (seconds written per second).
        private long outTimeUs = -1;
        private long reportTicks;
        private double pace;
        private bool ended;

        // The reader thread's own: the report being read.
        private long readingUs = -1;

        internal SaveProgress(double totalSeconds)
        {
            this.totalSeconds = totalSeconds;
        }

        /// <summary>
        /// How much of the file is written (0 to 1), and whether ffmpeg is finishing the file, which says nothing about
        /// how far it is.
        /// </summary>
        internal void Read(out float fraction, out bool finishing)
        {
            long now = Stopwatch.GetTimestamp();
            lock (gate)
            {
                double written = Math.Max(0, outTimeUs) / 1000000.0;
                fraction = totalSeconds > 0 ? (float)Math.Max(0.0, Math.Min(1.0, written / totalSeconds)) : 0f;
                if (ended)
                {
                    finishing = true;
                    return;
                }

                if (reportTicks == 0)
                {
                    finishing = false;
                    return;
                }

                double since = (now - reportTicks) / (double)Stopwatch.Frequency;
                finishing = since > QuietSeconds || (totalSeconds > 0 && written + pace * since >= totalSeconds - EndSlackSeconds);
            }
        }

        /// <summary>Called on ffmpeg's stdout reader thread with each line.</summary>
        internal void OnLine(string line)
        {
            int equals = line.IndexOf('=');
            if (equals <= 0)
            {
                return;
            }

            string key = line.Substring(0, equals).Trim();
            string value = line.Substring(equals + 1).Trim();
            if (key == "out_time_us" || key == "out_time_ms")
            {
                // Both are in microseconds, whatever the second's name says; the value is N/A until something is out.
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long microseconds) && microseconds >= 0)
                {
                    readingUs = microseconds;
                }
            }
            else if (key == "progress")
            {
                // The line that ends each report.
                long now = Stopwatch.GetTimestamp();
                lock (gate)
                {
                    if (readingUs >= 0)
                    {
                        if (outTimeUs >= 0 && reportTicks != 0 && now > reportTicks)
                        {
                            pace = Math.Max(0, readingUs - outTimeUs) / 1000000.0 / ((now - reportTicks) / (double)Stopwatch.Frequency);
                        }

                        outTimeUs = Math.Max(outTimeUs, readingUs);
                    }

                    reportTicks = now;
                    ended |= value == "end";
                }

                readingUs = -1;
            }
        }
    }
}