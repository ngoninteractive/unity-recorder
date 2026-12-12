using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using UnityEditor;

namespace Ngon.Recorder
{
    /// <summary>Finds ffmpeg and ffprobe, picks the video encoder, and builds the encoder's arguments.</summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class Ffmpeg
    {
        private const string PathKey = "NgonRecorder.FfmpegPath";
        private const string EncoderKey = "NgonRecorder.AutoEncoder";
        private const string SoxrKey = "NgonRecorder.Soxr";
        private const string ColorTags = "-color_range tv -colorspace bt709 -color_primaries bt709 -color_trc bt709 -chroma_sample_location center";

        private static readonly EncoderChoice[] AutoOrder = { EncoderChoice.Nvenc, EncoderChoice.Amf, EncoderChoice.QuickSync, EncoderChoice.X264 };
        private static readonly object ProbeLock = new object();
        private static Thread probeThread;
        private static volatile string probedEncoder;
        private static string lastRunning;
        private static string optionFilesFor;
        private static bool optionFiles;

        private static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;
        private static string ExeName(string name) => IsWindows ? name + ".exe" : name;

        /// <summary>The ffmpeg to use, or null when none runs. A set path in the settings is the only one tried.</summary>
        internal static string FindFfmpeg()
        {
            string set = RecorderSettings.instance.FfmpegPath;
            if (!string.IsNullOrWhiteSpace(set))
            {
                set = set.Trim().Trim('"');
                return Runs(set) ? set : null;
            }

            string cached = SessionState.GetString(PathKey, "");
            if (cached.Length > 0 && File.Exists(cached))
            {
                return cached;
            }

            foreach (string candidate in Candidates())
            {
                if (Runs(candidate))
                {
                    SessionState.SetString(PathKey, candidate);
                    return candidate;
                }
            }

            return null;
        }

        /// <summary>ffprobe beside the ffmpeg in use, or null.</summary>
        internal static string FindFfprobe()
        {
            string ffmpeg = FindFfmpeg();
            if (ffmpeg == null)
            {
                return null;
            }

            string probe = Path.Combine(Path.GetDirectoryName(ffmpeg) ?? "", ExeName("ffprobe"));
            return File.Exists(probe) ? probe : null;
        }

        private static IEnumerable<string> Candidates()
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (IsWindows && local.Length > 0)
            {
                string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
                if (Directory.Exists(packages))
                {
                    foreach (string package in Directory.GetDirectories(packages, "Gyan.FFmpeg*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                    {
                        foreach (string build in Directory.GetDirectories(package, "ffmpeg-*").OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
                        {
                            yield return Path.Combine(build, "bin", "ffmpeg.exe");
                        }
                    }
                }

                yield return Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
            }

            string pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string folder in pathVariable.Split(Path.PathSeparator))
            {
                if (folder.Trim().Length > 0)
                {
                    yield return Path.Combine(folder.Trim().Trim('"'), ExeName("ffmpeg"));
                }
            }

            if (!IsWindows)
            {
                yield return "/opt/homebrew/bin/ffmpeg";
                yield return "/usr/local/bin/ffmpeg";
                yield return "/usr/bin/ffmpeg";
            }
        }

        private static bool Runs(string path)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            if (path == lastRunning)
            {
                return true;
            }

            if (RunQuiet(path, "-hide_banner -version", 10000, out _) != 0)
            {
                return false;
            }

            lastRunning = path;
            return true;
        }

        /// <summary>Runs a process to its end and returns its exit code (-1 when it could not run or timed out).</summary>
        internal static int RunQuiet(string file, string arguments, int timeoutMs, out string output)
        {
            output = "";
            try
            {
                using (var process = new Process())
                {
                    process.StartInfo = new ProcessStartInfo(file, arguments)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = false
                    };
                    var stdout = new StringBuilder();
                    var stderr = new StringBuilder();
                    process.OutputDataReceived += (_, e) =>
                    {
                        if (e.Data != null)
                        {
                            lock (stdout)
                            {
                                stdout.AppendLine(e.Data);
                            }
                        }
                    };
                    process.ErrorDataReceived += (_, e) =>
                    {
                        if (e.Data != null)
                        {
                            lock (stderr)
                            {
                                stderr.AppendLine(e.Data);
                            }
                        }
                    };
                    process.Start();
                    process.BeginOutputReadLine();
                    process.BeginErrorReadLine();
                    if (!process.WaitForExit(timeoutMs))
                    {
                        try
                        {
                            process.Kill();
                        }
                        catch (Exception)
                        {
                            // Already gone.
                        }

                        return -1;
                    }

                    process.WaitForExit();
                    lock (stdout)
                    {
                        lock (stderr)
                        {
                            output = stdout + stderr.ToString();
                        }
                    }

                    return process.ExitCode;
                }
            }
            catch (Exception e)
            {
                output = e.Message;
                return -1;
            }
        }

        /// <summary>Starts working out Auto's encoder in the background, so a recording's start needn't wait for it.</summary>
        internal static void WarmUp()
        {
            if (RecorderSettings.instance.Encoder != EncoderChoice.Auto || KnownAutoEncoder() != null)
            {
                return;
            }

            string ffmpeg = FindFfmpeg();
            if (ffmpeg == null)
            {
                return;
            }

            lock (ProbeLock)
            {
                if (probeThread != null)
                {
                    return;
                }

                probeThread = new Thread(() => ProbeAuto(ffmpeg)) { IsBackground = true, Name = "N-GON Recorder encoder probe" };
                probeThread.Start();
            }
        }

        /// <summary>The encoder to record with: the setting, or for Auto the first that encodes on this machine.</summary>
        internal static EncoderChoice ResolveEncoder(string ffmpeg)
        {
            EncoderChoice chosen = RecorderSettings.instance.Encoder;
            if (chosen != EncoderChoice.Auto)
            {
                return chosen;
            }

            Thread running;
            lock (ProbeLock)
            {
                running = probeThread;
            }

            running?.Join(30000);
            EncoderChoice? known = KnownAutoEncoder();
            return known ?? ProbeAuto(ffmpeg);
        }

        // Auto's answer, kept for the Editor session: in a static for the probe thread, in SessionState across reloads.
        private static EncoderChoice? KnownAutoEncoder()
        {
            string found = probedEncoder;
            if (found == null)
            {
                found = SessionState.GetString(EncoderKey, "");
            }
            else
            {
                SessionState.SetString(EncoderKey, found);
            }

            return Enum.TryParse(found, out EncoderChoice encoder) && encoder != EncoderChoice.Auto ? encoder : (EncoderChoice?)null;
        }

        private static EncoderChoice ProbeAuto(string ffmpeg)
        {
            EncoderChoice found = EncoderChoice.X264;
            foreach (EncoderChoice encoder in AutoOrder)
            {
                string arguments = "-hide_banner -loglevel error -nostats -f lavfi -i color=c=black:s=256x256:r=30 -frames:v 3 -pix_fmt nv12 -c:v " + CodecName(encoder) + " -f null -";
                if (RunQuiet(ffmpeg, arguments, 15000, out _) == 0)
                {
                    found = encoder;
                    break;
                }
            }

            probedEncoder = found.ToString();
            lock (ProbeLock)
            {
                probeThread = null;
            }

            return found;
        }

        /// <summary>Whether this ffmpeg has the soxr resampler. Checked once per Editor session.</summary>
        internal static bool HasSoxr(string ffmpeg)
        {
            string known = SessionState.GetString(SoxrKey, "");
            if (known.StartsWith(ffmpeg + "|", StringComparison.Ordinal))
            {
                return known.EndsWith("|1", StringComparison.Ordinal);
            }

            const string Arguments = "-hide_banner -loglevel error -nostats -f lavfi -i anullsrc=r=48000:cl=stereo -t 0.05 -af aresample=44100:resampler=soxr -f null -";
            bool has = RunQuiet(ffmpeg, Arguments, 15000, out _) == 0;
            SessionState.SetString(SoxrKey, ffmpeg + "|" + (has ? "1" : "0"));
            return has;
        }

        /// <summary>Whether this ffmpeg reads an option's value from a file (-/option path), which ffmpeg 7 added.</summary>
        internal static bool ReadsOptionFiles(string ffmpeg)
        {
            if (ffmpeg == optionFilesFor)
            {
                return optionFiles;
            }

            optionFilesFor = ffmpeg;
            optionFiles = VersionReadsOptionFiles(ffmpeg);
            return optionFiles;
        }

        private static bool VersionReadsOptionFiles(string ffmpeg)
        {
            if (RunQuiet(ffmpeg, "-hide_banner -version", 10000, out string output) != 0)
            {
                return false;
            }

            // "ffmpeg version 8.1.2-full_build-..." or a git build, "ffmpeg version N-127043-...", which is newer.
            const string Marker = "ffmpeg version ";
            int at = output.IndexOf(Marker, StringComparison.Ordinal);
            if (at < 0)
            {
                return false;
            }

            string version = output.Substring(at + Marker.Length);
            if (version.StartsWith("N-", StringComparison.Ordinal))
            {
                return true;
            }

            int end = 0;
            while (end < version.Length && char.IsDigit(version[end]))
            {
                end++;
            }

            return end > 0 && int.TryParse(version.Substring(0, end), NumberStyles.Integer, CultureInfo.InvariantCulture, out int major) && major >= 7;
        }

        internal static string CodecName(EncoderChoice encoder)
        {
            switch (encoder)
            {
                case EncoderChoice.Nvenc:
                    return "h264_nvenc";
                case EncoderChoice.Amf:
                    return "h264_amf";
                case EncoderChoice.QuickSync:
                    return "h264_qsv";
                default:
                    return "libx264";
            }
        }

        internal static string DisplayName(EncoderChoice encoder)
        {
            switch (encoder)
            {
                case EncoderChoice.Nvenc:
                    return "NVENC H.264";
                case EncoderChoice.Amf:
                    return "AMF H.264";
                case EncoderChoice.QuickSync:
                    return "Quick Sync H.264";
                case EncoderChoice.X264:
                    return "x264";
                default:
                    return "Auto";
            }
        }

        /// <summary>
        /// ffmpeg's arguments for one segment: raw NV12 frames on stdin, H.264 in a Matroska file. No B-frames, so the
        /// joined file's timestamps stay plain frame counts.
        /// </summary>
        internal static string SegmentArguments(EncoderChoice encoder, int quality, int width, int height, int fps, string outputFile)
        {
            var args = new StringBuilder();
            args.Append("-hide_banner -loglevel warning -nostats -y ");
            args.Append("-f rawvideo -pix_fmt nv12 -s ").Append(width).Append('x').Append(height);
            args.Append(" -framerate ").Append(fps).Append(' ').Append(ColorTags).Append(" -i - ");
            int gop = fps * 2;
            switch (encoder)
            {
                case EncoderChoice.Nvenc:
                {
                    long maxrate = Math.Max(20, (long)Math.Round(width * (double)height * fps * 0.35 / 1000000.0));
                    args.Append("-c:v h264_nvenc -preset p5 -tune hq -rc vbr -cq ").Append(quality);
                    args.Append(" -b:v 0 -maxrate ").Append(maxrate).Append("M -bufsize ").Append(maxrate * 2).Append('M');
                    args.Append(" -spatial-aq 1 -profile:v high");
                    break;
                }
                case EncoderChoice.Amf:
                    args.Append("-c:v h264_amf -quality quality -rc cqp -qp_i ").Append(quality).Append(" -qp_p ").Append(quality);
                    args.Append(" -profile:v high");
                    break;
                case EncoderChoice.QuickSync:
                    args.Append("-c:v h264_qsv -preset medium -global_quality ").Append(quality).Append(" -profile:v high");
                    break;
                default:
                    args.Append("-c:v libx264 -preset veryfast -crf ").Append(quality).Append(" -profile:v high");
                    break;
            }

            args.Append(" -bf 0 -g ").Append(gop).Append(' ').Append(ColorTags);
            args.Append(" -f matroska ").Append(Quote(outputFile));
            return args.ToString();
        }

        internal static string Quote(string path)
        {
            return "\"" + path.Replace("\"", "\\\"") + "\"";
        }

        internal static string Number(double value)
        {
            return value.ToString("0.######", CultureInfo.InvariantCulture);
        }

        /// <summary>The number of video packets in a file, by ffprobe, or -1.</summary>
        internal static long CountVideoFrames(string file)
        {
            string ffprobe = FindFfprobe();
            if (ffprobe == null || !File.Exists(file))
            {
                return -1;
            }

            string arguments = "-v error -select_streams v:0 -count_packets -show_entries stream=nb_read_packets -of csv=p=0 " + Quote(file);
            if (RunQuiet(ffprobe, arguments, 120000, out string output) != 0)
            {
                return -1;
            }

            foreach (string line in output.Split('\n'))
            {
                if (long.TryParse(line.Trim().TrimEnd(','), NumberStyles.Integer, CultureInfo.InvariantCulture, out long count))
                {
                    return count;
                }
            }

            return -1;
        }
    }
}