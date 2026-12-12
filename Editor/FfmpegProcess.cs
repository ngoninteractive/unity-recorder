using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Ngon.Recorder
{
    /// <summary>
    /// One running ffmpeg. Its stderr is drained as it comes into a capped buffer: a full stderr pipe blocks ffmpeg, and
    /// then whoever writes to its stdin. Its stdout, when a handler is given, is handed to it line by line on a reader
    /// thread.
    /// </summary>
    internal sealed class FfmpegProcess : IDisposable
    {
        private const int StderrCap = 16 * 1024;

        private readonly Process process;
        private readonly StringBuilder stderr = new StringBuilder();
        private readonly Action<string> onOutput;

        internal FfmpegProcess(string ffmpeg, string arguments, bool withStdin, Action<string> onOutput = null)
        {
            Arguments = arguments;
            this.onOutput = onOutput;
            process = new Process
            {
                StartInfo = new ProcessStartInfo(ffmpeg, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = withStdin,
                    RedirectStandardError = true,
                    RedirectStandardOutput = onOutput != null
                },
                EnableRaisingEvents = false
            };
            process.ErrorDataReceived += OnStderr;
            if (onOutput != null)
            {
                process.OutputDataReceived += OnStdout;
            }

            process.Start();
            process.BeginErrorReadLine();
            if (onOutput != null)
            {
                process.BeginOutputReadLine();
            }

            if (withStdin)
            {
                Input = process.StandardInput.BaseStream;
            }
        }

        internal string Arguments { get; }

        internal Stream Input { get; private set; }

        internal int Id => process.Id;

        internal bool HasExited
        {
            get
            {
                try
                {
                    return process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        internal int ExitCode => HasExited ? process.ExitCode : int.MinValue;

        internal string StderrTail
        {
            get
            {
                lock (stderr)
                {
                    return stderr.ToString().Trim();
                }
            }
        }

        private void OnStderr(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null)
            {
                return;
            }

            lock (stderr)
            {
                stderr.AppendLine(e.Data);
                if (stderr.Length > StderrCap)
                {
                    stderr.Remove(0, stderr.Length - StderrCap);
                }
            }
        }

        private void OnStdout(object sender, DataReceivedEventArgs e)
        {
            if (e.Data == null)
            {
                return;
            }

            try
            {
                onOutput(e.Data);
            }
            catch (Exception)
            {
                // A line the handler cannot take is skipped; the reader thread must go on.
            }
        }

        /// <summary>Closes stdin, which tells ffmpeg the input has ended.</summary>
        internal void CloseInput()
        {
            Stream input = Input;
            Input = null;
            if (input == null)
            {
                return;
            }

            try
            {
                input.Flush();
                input.Dispose();
            }
            catch (IOException)
            {
                // ffmpeg already went away; its exit code and stderr say why.
            }
        }

        /// <summary>Waits for ffmpeg to end and returns its exit code, or null when it is still running at the timeout.</summary>
        internal int? WaitForExit(int timeoutMs)
        {
            if (!process.WaitForExit(timeoutMs))
            {
                return null;
            }

            // The parameterless wait also waits for the stderr and stdout readers to reach the end.
            process.WaitForExit();
            return process.ExitCode;
        }

        internal void Kill()
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (Exception)
            {
                // Already gone.
            }
        }

        public void Dispose()
        {
            CloseInput();
            process.Dispose();
        }
    }
}