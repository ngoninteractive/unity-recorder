using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace Ngon.Recorder
{
    /// <summary>The video encoder ffmpeg uses. Auto picks the first that works on this machine.</summary>
    public enum EncoderChoice
    {
        Auto,
        [InspectorName("NVENC H.264")] Nvenc,
        [InspectorName("AMF H.264")] Amf,
        [InspectorName("Quick Sync H.264")] QuickSync,
        [InspectorName("x264")] X264
    }

    /// <summary>The Recorder's settings, kept per user and per project in UserSettings.</summary>
    [FilePath("UserSettings/NgonRecorderSettings.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class RecorderSettings : ScriptableSingleton<RecorderSettings>
    {
        public const int MinFps = 10;
        public const int MaxFps = 120;

        internal const string DefaultRoot = @"J:\Recordings";
        internal const string FallbackFolder = "Recordings";

        [Tooltip("Blank: J:\\Recordings\\<Product Name>. Otherwise an absolute path, or one relative to the project folder.")]
        public string OutputFolder = "";

        [Tooltip("Frames per second of the recorded video.")]
        public int Fps = 60;

        public EncoderChoice Encoder = EncoderChoice.Auto;

        [Tooltip("Constant quality: lower is better and larger (NVENC cq, x264 crf, AMF and Quick Sync qp).")]
        public int Quality = 19;

        public int AudioBitrateKbps = 256;

        [Tooltip("Leave blank to find ffmpeg by itself.")]
        public string FfmpegPath = "";

        public bool StartWhenPlayStarts;

        public bool StopWhenPlayStops = true;

        internal static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);

        [NonSerialized]
        private string resolvedFor;

        [NonSerialized]
        private string resolved;

        /// <summary>The default output folder: J:\Recordings\&lt;Product Name&gt;, from the product name now.</summary>
        internal static string DefaultFolder => Path.Combine(DefaultRoot, SafeName(Application.productName));

        /// <summary>The folder the settings ask for: the default when blank, else the path given.</summary>
        internal string ChosenDirectory
        {
            get
            {
                string folder = string.IsNullOrWhiteSpace(OutputFolder) ? DefaultFolder : OutputFolder.Trim().Trim('"');
                try
                {
                    return Path.GetFullPath(Path.IsPathRooted(folder) ? folder : Path.Combine(ProjectRoot, folder));
                }
                catch (Exception)
                {
                    return folder;
                }
            }
        }

        internal static string FallbackDirectory => Path.GetFullPath(Path.Combine(ProjectRoot, FallbackFolder));

        /// <summary>
        /// The output folder, created if missing. When it cannot be created (a drive this machine lacks), recordings go
        /// to the project's own Recordings folder instead.
        /// </summary>
        internal string OutputDirectory
        {
            get
            {
                string chosen = ChosenDirectory;
                if (chosen == resolvedFor && resolved != null)
                {
                    return resolved;
                }

                resolvedFor = chosen;
                try
                {
                    Directory.CreateDirectory(chosen);
                    resolved = chosen;
                }
                catch (Exception e)
                {
                    resolved = FallbackDirectory;
                    Debug.Log($"[N-GON Recorder] The output folder {chosen} cannot be created ({e.Message}); recordings go to {resolved}.");
                }

                return resolved;
            }
        }

        /// <summary>A name made safe for a file name.</summary>
        internal static string SafeName(string name)
        {
            char[] invalid = Path.GetInvalidFileNameChars();
            var safe = new StringBuilder();
            foreach (char c in name ?? "")
            {
                safe.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }

            string result = safe.ToString().Trim();
            return result.Length > 0 ? result : "Recording";
        }

        internal string PartsDirectory => Path.Combine(OutputDirectory, ".parts");

        internal int ClampedFps => Mathf.Clamp(Fps, MinFps, MaxFps);

        internal void SaveSettings()
        {
            Save(true);
        }
    }
}