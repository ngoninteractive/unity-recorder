using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Ngon.Recorder
{
    /// <summary>
    /// Joins a recording's segments into the final MP4. The video is copied as it is. Each segment's sound is fitted to
    /// its own video's length first: a difference of at most 0.2% (the audio device's clock against the system's) is
    /// stretched out, a larger one padded with silence or trimmed. That keeps the sound in sync at every segment's end.
    /// </summary>
    internal static class Muxer
    {
        internal const double StretchLimit = 0.002;
        private const double WarnSeconds = 0.05;

        internal sealed class Plan
        {
            public string Arguments;
            public string ListFile;

            /// <summary>The joined file's length: its parts' video lengths added up.</summary>
            public double Seconds;

            public readonly List<string> Warnings = new List<string>();
            public readonly List<string> Notes = new List<string>();
        }

        internal static Plan Build(SessionData session, string folder, bool soxr, bool graphFromFile)
        {
            var plan = new Plan();
            var segments = new List<SegmentData>();
            foreach (SegmentData segment in session.Segments)
            {
                if (segment.Frames > 0 && File.Exists(Path.Combine(folder, segment.VideoFile)))
                {
                    segments.Add(segment);
                }
            }

            if (segments.Count == 0)
            {
                return null;
            }

            int fps = Math.Max(1, session.Fps);
            var list = new StringBuilder();
            list.Append("ffconcat version 1.0\n");
            foreach (SegmentData segment in segments)
            {
                string video = Path.Combine(folder, segment.VideoFile).Replace('\\', '/');
                list.Append("file '").Append(video.Replace("'", "'\\''")).Append("'\n");
                list.Append("duration ").Append(Ffmpeg.Number(segment.Frames / (double)fps)).Append('\n');
                plan.Seconds += segment.Frames / (double)fps;
            }

            plan.ListFile = Path.Combine(folder, "segments.ffconcat");
            File.WriteAllText(plan.ListFile, list.ToString());

            var args = new StringBuilder();
            // -progress reports how far the file is written, about every half second, on stdout.
            args.Append("-hide_banner -loglevel warning -nostats -progress pipe:1 -y ");
            args.Append("-f concat -safe 0 -i ").Append(Ffmpeg.Quote(plan.ListFile)).Append(' ');

            var filter = new StringBuilder();
            for (int i = 0; i < segments.Count; i++)
            {
                SegmentData segment = segments[i];
                int rate = segment.SampleRate > 0 ? segment.SampleRate : Math.Max(8000, session.SampleRate);
                int channels = segment.Channels > 0 ? segment.Channels : Math.Max(1, session.Channels);
                string layout = Layout(channels);
                string audio = string.IsNullOrEmpty(segment.AudioFile) ? null : Path.Combine(folder, segment.AudioFile);
                bool hasSound = segment.Samples > 0 && audio != null && File.Exists(audio);
                if (hasSound)
                {
                    args.Append("-f f32le -ar ").Append(rate).Append(" -ch_layout ").Append(layout).Append(" -i ").Append(Ffmpeg.Quote(audio)).Append(' ');
                }
                else
                {
                    args.Append("-f lavfi -i anullsrc=r=").Append(rate).Append(":cl=").Append(layout).Append(' ');
                }

                double videoSeconds = segment.Frames / (double)fps;
                long wanted = (long)Math.Round(videoSeconds * rate);
                filter.Append('[').Append(i + 1).Append(":a]");
                if (hasSound)
                {
                    double soundSeconds = segment.Samples / (double)rate;
                    double ratio = soundSeconds / videoSeconds;
                    string what = $"part {i + 1}: sound {soundSeconds.ToString("0.000", CultureInfo.InvariantCulture)} s, video {videoSeconds.ToString("0.000", CultureInfo.InvariantCulture)} s";
                    if (segment.Samples != wanted && Math.Abs(ratio - 1.0) <= StretchLimit)
                    {
                        long stretchedRate = (long)Math.Round(segment.Samples / videoSeconds);
                        filter.Append("asetrate=").Append(stretchedRate).Append(",aresample=").Append(rate).Append(soxr ? ":resampler=soxr," : ",");
                        plan.Notes.Add(what + ", stretched");
                    }
                    else if (segment.Samples != wanted)
                    {
                        string how = segment.Samples < wanted ? "padded with silence" : "trimmed";
                        if (Math.Abs(soundSeconds - videoSeconds) > Math.Max(WarnSeconds, videoSeconds * StretchLimit))
                        {
                            plan.Warnings.Add(what + ", " + how);
                        }
                        else
                        {
                            plan.Notes.Add(what + ", " + how);
                        }
                    }
                }
                else
                {
                    plan.Notes.Add($"part {i + 1}: no sound, silence");
                }

                filter.Append("apad=whole_len=").Append(wanted).Append(",atrim=end_sample=").Append(wanted);
                filter.Append(",aformat=sample_fmts=fltp:sample_rates=").Append(Math.Max(8000, session.SampleRate > 0 ? session.SampleRate : rate));
                filter.Append(":channel_layouts=stereo[a").Append(i).Append("];");
            }

            for (int i = 0; i < segments.Count; i++)
            {
                filter.Append("[a").Append(i).Append(']');
            }

            filter.Append("concat=n=").Append(segments.Count).Append(":v=0:a=1[aout]");

            if (graphFromFile)
            {
                // A file keeps a recording of many parts within the Windows command-line limit.
                string graphFile = Path.Combine(folder, "audio.filtergraph");
                File.WriteAllText(graphFile, filter.ToString());
                args.Append("-/filter_complex ").Append(Ffmpeg.Quote(graphFile)).Append(' ');
            }
            else
            {
                args.Append("-filter_complex \"").Append(filter).Append("\" ");
            }

            args.Append("-map 0:v:0 -map \"[aout]\" -c:v copy -c:a aac -b:a ").Append(Math.Max(32, session.AudioBitrateKbps)).Append("k ");
            args.Append("-video_track_timescale ").Append(fps).Append(" -movflags +faststart ");
            args.Append(Ffmpeg.Quote(session.OutputPath));
            plan.Arguments = args.ToString();
            return plan;
        }

        internal static string Layout(int channels)
        {
            switch (channels)
            {
                case 1:
                    return "mono";
                case 2:
                    return "stereo";
                case 4:
                    return "quad";
                case 5:
                    return "5.0(side)";
                case 6:
                    return "5.1(side)";
                case 8:
                    return "7.1";
                case 12:
                    return "7.1.4";
                default:
                    return channels + "c";
            }
        }
    }
}