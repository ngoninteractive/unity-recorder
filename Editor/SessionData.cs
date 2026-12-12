using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;

namespace Ngon.Recorder
{
    /// <summary>
    /// What a recording has so far, kept as session.json in its temporary folder: enough to join the segments after a
    /// domain reload, or after the Editor went down mid-recording.
    /// </summary>
    [Serializable]
    internal sealed class SessionData
    {
        internal const string FileName = "session.json";

        public int FormatVersion = 1;
        public string Name;
        public string OutputPath;
        public string StartedAt;
        public int Width;
        public int Height;
        public int Fps;
        public int SampleRate;
        public int Channels;
        public string Encoder;
        public int Quality;
        public int AudioBitrateKbps;
        public List<SegmentData> Segments = new List<SegmentData>();

        internal static SessionData Load(string folder)
        {
            string path = Path.Combine(folder, FileName);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                var data = JsonUtility.FromJson<SessionData>(File.ReadAllText(path));
                if (data != null && data.Segments == null)
                {
                    data.Segments = new List<SegmentData>();
                }

                return data;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>
        /// Writes session.json, retrying briefly when another program holds the file (antivirus, the indexer, cloud
        /// sync). Never throws: a failure is logged and false returned.
        /// </summary>
        internal bool Save(string folder)
        {
            string path = Path.Combine(folder, FileName);
            string temporary = path + ".tmp";
            Exception last = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(temporary, JsonUtility.ToJson(this, true));
                    if (File.Exists(path))
                    {
                        File.Replace(temporary, path, null);
                    }
                    else
                    {
                        File.Move(temporary, path);
                    }

                    return true;
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    last = e;
                    Thread.Sleep(20 * (attempt + 1));
                }
            }

            Debug.LogWarning(Recorder.LogPrefix + "Could not write " + path + ": " + last?.Message);
            return false;
        }

        internal long TotalFrames
        {
            get
            {
                long total = 0;
                foreach (SegmentData segment in Segments)
                {
                    total += Math.Max(0, segment.Frames);
                }

                return total;
            }
        }
    }

    [Serializable]
    internal sealed class SegmentData
    {
        public string VideoFile;
        public string AudioFile;

        /// <summary>Frames in the video file; -1 until the segment ended cleanly.</summary>
        public long Frames = -1;

        /// <summary>Samples per channel in the sound file; -1 until the segment ended cleanly.</summary>
        public long Samples = -1;

        public int SampleRate;
        public int Channels;
        public long RepeatedFrames;
        public long SkippedFrames;
        public long DroppedSamples;

        /// <summary>Samples per channel of silence added to keep the sound level with the clock.</summary>
        public long PaddedSamples;

        /// <summary>The fewest and most channels the mixer delivered (0 when it delivered nothing but silence).</summary>
        public int InChannelsMin;

        public int InChannelsMax;

        public int FailedReadbacks;
        public double RecordedSeconds;
    }
}