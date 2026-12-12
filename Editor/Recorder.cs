using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Debug = UnityEngine.Debug;
using Object = UnityEngine.Object;

namespace Ngon.Recorder
{
    /// <summary>Where the Recorder is.</summary>
    public enum RecorderState
    {
        /// <summary>Nothing is being recorded or saved.</summary>
        Idle,

        /// <summary>A recording is running (the Editor may be paused, which freezes it).</summary>
        Recording,

        /// <summary>A recording waits for the next Play to continue, or for Stop to save it.</summary>
        Paused,

        /// <summary>No recording is open and a finished one is still being written.</summary>
        Saving
    }

    /// <summary>
    /// Records the game's picture in Play Mode and FMOD's sound into one MP4. A recording is a list of parts, one per
    /// Play session that records; Stop joins them into the final file.
    /// </summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [InitializeOnLoad]
    public static class Recorder
    {
        internal const string LogPrefix = "[N-GON Recorder] ";

        private const string ActiveKey = "NgonRecorder.ActiveFolder";
        private const string PendingSavesKey = "NgonRecorder.PendingSaves";
        private const string LastSavedKey = "NgonRecorder.LastSaved";
        private const string WindowOpenKey = "NgonRecorder.WindowOpen";
        private const string TaskName = "N-GON Recorder";
        private const double WindowCheckSeconds = 0.5;
        private const int QuitSaveTimeoutMs = 30 * 60 * 1000;

        // Unity marks a background task as not responding after 5 seconds without a report.
        private const double TaskReportSeconds = 1.0;

        private sealed class Recording
        {
            public SessionData Data;
            public string Folder;
            public Segment Open;
        }

        private sealed class Segment
        {
            public SegmentData Data;
            public VideoPipeline Video;
            public SoundCapture Sound;
            public readonly Stopwatch Clock = new Stopwatch();
            public long SkippedFrames;
        }

        private sealed class SaveJob
        {
            public SessionData Data;
            public string Folder;
            public FfmpegProcess Process;
            public Muxer.Plan Plan;
            public SaveProgress Tracker;

            // The Background Tasks entry (-1 when none) and what it last showed.
            public int TaskId = -1;
            public float ShownFraction = -1f;
            public bool ShownFinishing;
            public double NextReport;
        }

        private static readonly List<SaveJob> Saves = new List<SaveJob>();

        // The folders of the recording that is open or paused and of every save running: never listed as unfinished,
        // never saved twice.
        private static readonly object FoldersLock = new object();
        private static readonly HashSet<string> InUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static Recording active;
        private static CaptureHook driver;
        private static bool driverFailed;
        private static RenderTexture captureTexture;
        private static double nextWindowCheck;
        private static List<string> unfinishedFolders = new List<string>();
        private static int unfinishedVersion;
        private static bool scanning;
        private static bool scanAgain;

        /// <summary>Raised on the main thread with the path of each recording saved.</summary>
        public static event Action<string> Saved;

        static Recorder()
        {
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            EditorApplication.pauseStateChanged += OnPauseStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += OnQuitting;
            EditorApplication.update += OnEditorUpdate;
            RemoveLeftoverTasks();
            Restore();
        }

        /// <summary>Where the Recorder is now.</summary>
        public static RecorderState State
        {
            get
            {
                if (active != null)
                {
                    return active.Open != null ? RecorderState.Recording : RecorderState.Paused;
                }

                return Saves.Count > 0 ? RecorderState.Saving : RecorderState.Idle;
            }
        }

        /// <summary>True while a part is open (also while the Editor is paused, which freezes it).</summary>
        public static bool IsRecording => active != null && active.Open != null;

        /// <summary>The last file saved in this Editor session, or null.</summary>
        public static string LastSavedPath
        {
            get
            {
                string path = SessionState.GetString(LastSavedKey, "");
                return path.Length > 0 ? path : null;
            }
        }

        /// <summary>Seconds recorded so far in the open or paused recording.</summary>
        internal static double RecordedSeconds
        {
            get
            {
                if (active == null)
                {
                    return 0;
                }

                double seconds = 0;
                foreach (SegmentData segment in active.Data.Segments)
                {
                    if (active.Open == null || segment != active.Open.Data)
                    {
                        seconds += segment.RecordedSeconds;
                    }
                }

                if (active.Open != null)
                {
                    seconds += active.Open.Clock.Elapsed.TotalSeconds;
                }

                return seconds;
            }
        }

        internal static bool IsEditorPausedWhileRecording => IsRecording && !active.Open.Clock.IsRunning;

        /// <summary>
        /// The oldest save still running: its file's name, how much of it is written (0 to 1), and whether ffmpeg is
        /// finishing the file, which has no measure. False when nothing is being saved.
        /// </summary>
        internal static bool TryGetSave(out string fileName, out float fraction, out bool finishing)
        {
            if (Saves.Count == 0)
            {
                fileName = null;
                fraction = 0f;
                finishing = false;
                return false;
            }

            SaveJob job = Saves[0];
            fileName = Path.GetFileName(job.Data.OutputPath);
            job.Tracker.Read(out fraction, out finishing);
            return true;
        }

        /// <summary>Temporary folders of recordings that were never saved (the Editor went down while they were open).</summary>
        internal static IReadOnlyList<string> Unfinished
        {
            get
            {
                lock (FoldersLock)
                {
                    return unfinishedFolders;
                }
            }
        }

        /// <summary>Changes whenever <see cref="Unfinished"/> does.</summary>
        internal static int UnfinishedVersion
        {
            get
            {
                lock (FoldersLock)
                {
                    return unfinishedVersion;
                }
            }
        }

        /// <summary>The size the next recording will have, or the open one has (even numbers).</summary>
        internal static Vector2Int RecordedSize
        {
            get
            {
                if (active != null && active.Data.Width > 0)
                {
                    return new Vector2Int(active.Data.Width, active.Data.Height);
                }

                int width;
                int height;
                if (EditorApplication.isPlaying)
                {
                    width = Screen.width;
                    height = Screen.height;
                }
                else
                {
                    PlayModeWindow.GetRenderingResolution(out uint w, out uint h);
                    width = (int)w;
                    height = (int)h;
                }

                return new Vector2Int(width & ~1, height & ~1);
            }
        }

        /// <summary>
        /// Starts recording, or continues a paused recording with a new part. In Edit Mode it only says that recording
        /// starts in Play Mode.
        /// </summary>
        public static void StartRecording()
        {
            if (!EditorApplication.isPlaying)
            {
                Debug.Log(LogPrefix + (active != null ? "The paused recording continues when Play starts." : "Recording starts in Play Mode."));
                return;
            }

            if (active == null)
            {
                active = CreateRecording();
                if (active == null)
                {
                    return;
                }
            }

            if (active.Open == null)
            {
                BeginSegment();
            }
        }

        /// <summary>Stops the recording, open or paused, and saves it in the background.</summary>
        public static void StopRecording()
        {
            if (active == null)
            {
                return;
            }

            if (active.Open != null)
            {
                FinalizeSegment();
            }

            if (active == null)
            {
                return;
            }

            Recording recording = active;
            active = null;
            SessionState.EraseString(ActiveKey);
            Notify("Saving recording");
            StartSave(recording.Data, recording.Folder, false);
        }

        /// <summary>The Start key: works only while the Recorder window is open.</summary>
        internal static void HandleStartKey()
        {
            if (IsWindowOpen)
            {
                StartRecording();
            }
        }

        /// <summary>The Stop key: works only while the Recorder window is open.</summary>
        internal static void HandleStopKey()
        {
            if (IsWindowOpen)
            {
                StopRecording();
            }
        }

        /// <summary>
        /// Open, docked or floating. A window docked in the main window is destroyed while another window is maximized
        /// (Play Maximized) and made again after, so it counts as open while hidden that way.
        /// </summary>
        internal static bool IsWindowOpen => EditorWindow.HasOpenInstances<RecorderWindow>() || (SessionState.GetBool(WindowOpenKey, false) && AnyWindowMaximized());

        internal static void OnWindowEnabled()
        {
            SessionState.SetBool(WindowOpenKey, true);
            Ffmpeg.WarmUp();
            RefreshUnfinished();
            if (EditorApplication.isPlaying)
            {
                EnsureDriver();
            }
        }

        private static bool AnyWindowMaximized()
        {
            foreach (EditorWindow window in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                if (window != null && window.maximized)
                {
                    return true;
                }
            }

            return false;
        }

        private static string FolderKey(string folder)
        {
            try
            {
                return Path.GetFullPath(folder).TrimEnd('\\', '/');
            }
            catch (Exception)
            {
                return folder;
            }
        }

        /// <summary>Marks a folder in use; false when it already is.</summary>
        private static bool TryClaim(string folder)
        {
            lock (FoldersLock)
            {
                if (!InUse.Add(FolderKey(folder)))
                {
                    return false;
                }

                int before = unfinishedFolders.Count;
                List<string> left = unfinishedFolders.Where(f => !string.Equals(FolderKey(f), FolderKey(folder), StringComparison.OrdinalIgnoreCase)).ToList();
                if (left.Count != before)
                {
                    unfinishedFolders = left;
                    unfinishedVersion++;
                }

                return true;
            }
        }

        private static void ReleaseFolder(string folder)
        {
            if (folder == null)
            {
                return;
            }

            lock (FoldersLock)
            {
                InUse.Remove(FolderKey(folder));
            }
        }

        private static Recording CreateRecording()
        {
            string ffmpeg = Ffmpeg.FindFfmpeg();
            if (ffmpeg == null)
            {
                Debug.LogError(LogPrefix + "ffmpeg was not found. Install it (winget install Gyan.FFmpeg) or set its path in Preferences > N-GON Recorder.");
                return null;
            }

            RecorderSettings settings = RecorderSettings.instance;
            EncoderChoice encoder = Ffmpeg.ResolveEncoder(ffmpeg);
            string outputFolder = settings.OutputDirectory;
            string name = RecorderSettings.SafeName(Application.productName) + " " + DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
            string unique = name;
            for (int n = 2; File.Exists(Path.Combine(outputFolder, unique + ".mp4")) || Directory.Exists(Path.Combine(settings.PartsDirectory, unique)); n++)
            {
                unique = name + " (" + n + ")";
            }

            var recording = new Recording
            {
                Folder = Path.Combine(settings.PartsDirectory, unique),
                Data = new SessionData
                {
                    Name = unique,
                    OutputPath = Path.Combine(outputFolder, unique + ".mp4"),
                    StartedAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture),
                    Fps = settings.ClampedFps,
                    Encoder = encoder.ToString(),
                    Quality = Mathf.Clamp(settings.Quality, 0, 51),
                    AudioBitrateKbps = Mathf.Clamp(settings.AudioBitrateKbps, 32, 512)
                }
            };

            try
            {
                Directory.CreateDirectory(recording.Folder);
            }
            catch (Exception e)
            {
                Debug.LogError(LogPrefix + "Could not create " + recording.Folder + ": " + e.Message);
                return null;
            }

            TryClaim(recording.Folder);
            recording.Data.Save(recording.Folder);
            SessionState.SetString(ActiveKey, recording.Folder);
            return recording;
        }

        private static void BeginSegment()
        {
            if (!EnsureDriver())
            {
                Fail("the capture component could not be added to the scene", null);
                return;
            }

            SessionData data = active.Data;
            int number = data.Segments.Count + 1;
            var segment = new Segment
            {
                Data = new SegmentData
                {
                    VideoFile = $"video-{number:00}.mkv",
                    AudioFile = $"audio-{number:00}.f32"
                }
            };

            int sampleRate = 0;
            int channels = 0;
            try
            {
                FMOD.System core = FMODUnity.RuntimeManager.CoreSystem;
                if (!AudioTap.TryGetFormat(core, out sampleRate, out channels, out FMOD.SPEAKERMODE mode))
                {
                    Debug.LogWarning(LogPrefix + "FMOD's mixer format is unknown; this part is recorded without sound.");
                }
                else if (!AudioTap.Attach(core, channels, mode, out string problem))
                {
                    Debug.LogWarning(LogPrefix + "Could not tap FMOD's mix (" + problem + "); this part is recorded without sound.");
                }
                else
                {
                    try
                    {
                        segment.Sound = AudioTap.BeginFile(Path.Combine(active.Folder, segment.Data.AudioFile), sampleRate, channels);
                    }
                    catch (Exception e)
                    {
                        AudioTap.Detach();
                        Debug.LogWarning(LogPrefix + "Could not start the sound file (" + e.Message + "); this part is recorded without sound.");
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning(LogPrefix + "FMOD is not available (" + e.Message + "); this part is recorded without sound.");
            }

            if (segment.Sound == null)
            {
                segment.Data.AudioFile = null;
                sampleRate = data.SampleRate > 0 ? data.SampleRate : 48000;
                channels = data.Channels > 0 ? data.Channels : 2;
            }

            segment.Data.SampleRate = sampleRate;
            segment.Data.Channels = channels;
            if (data.SampleRate <= 0)
            {
                data.SampleRate = sampleRate;
                data.Channels = channels;
            }

            data.Segments.Add(segment.Data);
            data.Save(active.Folder);
            active.Open = segment;

            if (data.Width > 0 && !OpenVideo(segment))
            {
                return;
            }

            if (!EditorApplication.isPaused)
            {
                StartClock(segment);
            }

            if (number > 1)
            {
                Debug.Log(LogPrefix + "Recording continues (part " + number + ").");
            }

            Notify("Recording");
        }

        // The picture and the sound start together: the sound is kept level with this moment.
        private static void StartClock(Segment segment)
        {
            long now = Stopwatch.GetTimestamp();
            segment.Clock.Start();
            if (segment.Sound != null)
            {
                AudioTap.StartCapturing(now);
            }
        }

        private static void StopClock(Segment segment)
        {
            segment.Clock.Stop();
            AudioTap.StopCapturing();
        }

        private static bool OpenVideo(Segment segment)
        {
            SessionData data = active.Data;
            try
            {
                EncoderChoice encoder = Enum.TryParse(data.Encoder, out EncoderChoice parsed) ? parsed : EncoderChoice.X264;
                segment.Video = new VideoPipeline(Ffmpeg.FindFfmpeg(), encoder, data.Quality, data.Width, data.Height, data.Fps, Path.Combine(active.Folder, segment.Data.VideoFile));
                return true;
            }
            catch (Exception e)
            {
                Fail("could not start the video encoder: " + e.Message, null);
                return false;
            }
        }

        private static int ClampToInt(long value)
        {
            return (int)Math.Min(value, int.MaxValue);
        }

        /// <summary>Called by the capture hook at the end of every frame in Play Mode.</summary>
        internal static void OnEndOfFrame()
        {
            Segment segment = active?.Open;
            if (segment == null)
            {
                return;
            }

            if (segment.Video != null && segment.Video.Error != null)
            {
                Fail(segment.Video.Error, segment.Video.StderrTail);
                return;
            }

            if (!segment.Clock.IsRunning)
            {
                return;
            }

            SessionData data = active.Data;
            long queued = segment.Video?.FramesQueued ?? 0;
            long due = FramePacing.Due(segment.Clock.Elapsed.TotalSeconds, data.Fps, queued);
            if (due <= 0)
            {
                segment.SkippedFrames++;
                return;
            }

            if (segment.Video == null)
            {
                data.Width = Screen.width & ~1;
                data.Height = Screen.height & ~1;
                if (data.Width < 2 || data.Height < 2)
                {
                    return;
                }

                data.Save(active.Folder);
                if (!OpenVideo(segment))
                {
                    return;
                }

                Debug.Log(LogPrefix + $"Recording started: {data.Width}x{data.Height} at {data.Fps} fps, {Ffmpeg.DisplayName(Enum.TryParse(data.Encoder, out EncoderChoice e) ? e : EncoderChoice.X264)}, to {data.OutputPath}");
            }
            else if (segment.Video.Congested)
            {
                segment.Video.ExtendLast(ClampToInt(due));
                segment.SkippedFrames++;
                return;
            }

            if (!EnsureCaptureTexture())
            {
                return;
            }

            ScreenCapture.CaptureScreenshotIntoRenderTexture(captureTexture);
            FramePacing.Split(due, queued > 0, out long repeatPrevious, out long newFrame);
            if (repeatPrevious > 0)
            {
                segment.Video.ExtendLast(ClampToInt(repeatPrevious));
            }

            segment.Video.Submit(captureTexture, ClampToInt(newFrame), SystemInfo.graphicsUVStartsAtTop);
        }

        private static bool EnsureCaptureTexture()
        {
            int width = Screen.width;
            int height = Screen.height;
            if (width < 2 || height < 2)
            {
                return false;
            }

            if (captureTexture != null && captureTexture.width == width && captureTexture.height == height)
            {
                return true;
            }

            ReleaseCaptureTexture();
            GraphicsFormat format = QualitySettings.activeColorSpace == ColorSpace.Linear ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
            captureTexture = new RenderTexture(width, height, 0, format)
            {
                name = "N-GON Recorder capture",
                hideFlags = HideFlags.HideAndDontSave,
                useMipMap = false,
                autoGenerateMips = false
            };
            captureTexture.Create();
            return true;
        }

        private static void ReleaseCaptureTexture()
        {
            if (captureTexture != null)
            {
                captureTexture.Release();
                Object.DestroyImmediate(captureTexture);
            }

            captureTexture = null;
        }

        /// <summary>
        /// Ends the open part: both streams stop, the files are completed and their lengths written down. A part whose
        /// encoder failed keeps the frames that reached its file; only a part with none is dropped.
        /// </summary>
        private static void FinalizeSegment()
        {
            Segment segment = active.Open;
            active.Open = null;
            StopClock(segment);
            SessionData data = active.Data;
            int number = data.Segments.IndexOf(segment.Data) + 1;
            double seconds = segment.Clock.Elapsed.TotalSeconds;
            string videoPath = Path.Combine(active.Folder, segment.Data.VideoFile);

            if (segment.Video != null)
            {
                VideoPipeline video = segment.Video;
                if (video.Error == null)
                {
                    long target = FramePacing.AtEnd(seconds, data.Fps);
                    if (target > video.FramesQueued)
                    {
                        video.ExtendLast(ClampToInt(target - video.FramesQueued));
                    }

                    video.Finish();
                }
                else
                {
                    video.Abort();
                }

                long written = video.FramesWritten;
                segment.Data.Frames = written;
                segment.Data.RepeatedFrames = video.RepeatedFrames;
                segment.Data.FailedReadbacks = video.FailedReadbacks;
                if (video.Error != null && written > 0)
                {
                    long kept = Math.Max(0, Ffmpeg.CountVideoFrames(videoPath));
                    segment.Data.Frames = kept;
                    Debug.LogWarning(LogPrefix + $"Part {number}: the video encoder failed ({video.Error}); {kept} of {written} frames were kept." + StderrNote(video.StderrTail));
                }

                video.Dispose();
            }
            else
            {
                segment.Data.Frames = 0;
            }

            segment.Data.SkippedFrames = segment.SkippedFrames;
            segment.Data.RecordedSeconds = seconds;
            FinishSound(segment);

            if (segment.Data.Frames <= 0)
            {
                // Nothing was captured or nothing reached the file: the part is dropped.
                data.Segments.Remove(segment.Data);
                DeleteQuietly(videoPath);
                if (segment.Data.AudioFile != null)
                {
                    DeleteQuietly(Path.Combine(active.Folder, segment.Data.AudioFile));
                }
            }

            data.Save(active.Folder);
        }

        private static string StderrNote(string stderr)
        {
            return string.IsNullOrEmpty(stderr) ? "" : "\nffmpeg said:\n" + Tail(stderr, 1500);
        }

        private static void FinishSound(Segment segment)
        {
            SoundCapture sound = segment.Sound;
            if (sound == null)
            {
                segment.Data.Samples = 0;
                return;
            }

            try
            {
                AudioTap.Detach();
            }
            catch (Exception e)
            {
                Debug.LogWarning(LogPrefix + "Removing the FMOD tap failed: " + e.Message);
            }

            AudioTap.EndFile();
            sound.Finish();
            SegmentData data = segment.Data;
            data.Samples = sound.SamplesWritten;
            data.DroppedSamples = sound.DroppedSamples;
            data.PaddedSamples = sound.PaddedSamples;
            data.InChannelsMin = sound.MinInChannels;
            data.InChannelsMax = sound.MaxInChannels;
            if (sound.Error != null)
            {
                Debug.LogWarning(LogPrefix + "Writing the sound failed: " + sound.Error);
            }
        }

        /// <summary>Stops a recording that cannot go on. Its parts stay on disk, to be saved from the window.</summary>
        private static void Fail(string error, string stderr)
        {
            if (active?.Open != null)
            {
                Segment segment = active.Open;
                active.Open = null;
                StopClock(segment);
                if (segment.Video != null)
                {
                    segment.Video.Abort();
                    stderr = stderr ?? segment.Video.StderrTail;
                    segment.Video.Dispose();
                }

                segment.Data.Frames = -1;
                segment.Data.RecordedSeconds = segment.Clock.Elapsed.TotalSeconds;
                FinishSound(segment);
                active.Data.Save(active.Folder);
            }

            ReportFailure(error, stderr);
        }

        private static void ReportFailure(string error, string stderr)
        {
            string folder = active?.Folder;
            bool hasParts = active != null && active.Data.Segments.Count > 0;
            active = null;
            SessionState.EraseString(ActiveKey);
            if (hasParts)
            {
                Debug.LogError(LogPrefix + "Recording stopped: " + error + ". Its parts are kept in " + folder + StderrNote(stderr));
            }
            else
            {
                Debug.LogError(LogPrefix + "Recording stopped: " + error + "." + StderrNote(stderr));
                if (folder != null)
                {
                    DeleteFolderQuietly(folder);
                }
            }

            ReleaseFolder(folder);
            RefreshUnfinished();
        }

        private static string Tail(string text, int length)
        {
            return text.Length <= length ? text : "..." + text.Substring(text.Length - length);
        }

        /// <summary>Starts joining a recording's parts. The caller holds the folder's claim; the save releases it.</summary>
        private static void StartSave(SessionData data, string folder, bool wait)
        {
            Muxer.Plan plan;
            string ffmpeg = Ffmpeg.FindFfmpeg();
            if (ffmpeg == null)
            {
                Debug.LogError(LogPrefix + "ffmpeg was not found, so nothing was saved. The parts are kept in " + folder);
                ReleaseFolder(folder);
                RefreshUnfinished();
                Notify("Saving failed");
                return;
            }

            try
            {
                plan = Muxer.Build(data, folder, Ffmpeg.HasSoxr(ffmpeg), Ffmpeg.ReadsOptionFiles(ffmpeg));
            }
            catch (Exception e)
            {
                Debug.LogError(LogPrefix + "Could not prepare the save: " + e.Message + ". The parts are kept in " + folder);
                ReleaseFolder(folder);
                RefreshUnfinished();
                Notify("Saving failed");
                return;
            }

            if (plan == null)
            {
                Debug.Log(LogPrefix + "Nothing was recorded.");
                DeleteFolderQuietly(folder);
                ReleaseFolder(folder);
                return;
            }

            foreach (string warning in plan.Warnings)
            {
                Debug.LogWarning(LogPrefix + "Sound and video lengths differ, " + warning + ".");
            }

            var job = new SaveJob { Data = data, Folder = folder, Plan = plan, Tracker = new SaveProgress(plan.Seconds) };
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(data.OutputPath) ?? ".");
                job.Process = new FfmpegProcess(ffmpeg, plan.Arguments, false, job.Tracker.OnLine);
            }
            catch (Exception e)
            {
                Debug.LogError(LogPrefix + "Could not start ffmpeg to save: " + e.Message + ". The parts are kept in " + folder);
                ReleaseFolder(folder);
                RefreshUnfinished();
                Notify("Saving failed");
                return;
            }

            job.TaskId = Progress.Start(TaskName, "Saving " + Path.GetFileName(data.OutputPath));
            Saves.Add(job);
            if (wait)
            {
                job.Process.WaitForExit(QuitSaveTimeoutMs);
                CompleteSave(job);
            }
        }

        private static void CompleteSave(SaveJob job)
        {
            Saves.Remove(job);
            SessionData data = job.Data;
            bool saved = false;
            try
            {
                int? exit = job.Process.HasExited ? job.Process.WaitForExit(10000) : null;
                string stderr = job.Process.StderrTail;
                if (exit == null)
                {
                    job.Process.Kill();
                }

                job.Process.Dispose();
                if (exit == 0 && File.Exists(data.OutputPath) && new FileInfo(data.OutputPath).Length > 0)
                {
                    saved = true;
                    Debug.Log(LogPrefix + SavedLine(data, job.Plan));
                    DeleteFolderQuietly(job.Folder);
                    SessionState.SetString(LastSavedKey, data.OutputPath);
                    ReleaseFolder(job.Folder);
                    RefreshUnfinished();
                }
                else
                {
                    Debug.LogError(LogPrefix + "Saving " + data.OutputPath + " failed (ffmpeg exit " + (exit?.ToString() ?? "none") + "). The parts are kept in " + job.Folder + StderrNote(stderr));
                    ReleaseFolder(job.Folder);
                    RefreshUnfinished();
                }
            }
            finally
            {
                FinishTask(job, saved);
                Notify(saved ? "Recording saved" : "Saving failed");
            }

            if (saved)
            {
                try
                {
                    Saved?.Invoke(data.OutputPath);
                }
                catch (Exception e)
                {
                    Debug.LogException(e);
                }
            }
        }

        /// <summary>Shows a running save's progress in Unity's status bar and Background Tasks window.</summary>
        private static void ReportTask(SaveJob job)
        {
            if (job.TaskId < 0)
            {
                return;
            }

            job.Tracker.Read(out float fraction, out bool finishing);
            double now = EditorApplication.timeSinceStartup;
            bool changed = finishing != job.ShownFinishing || Math.Abs(fraction - job.ShownFraction) >= 0.005f;
            if (!changed && now < job.NextReport)
            {
                return;
            }

            if (!Progress.Exists(job.TaskId))
            {
                job.TaskId = -1;
                return;
            }

            job.ShownFraction = fraction;
            job.ShownFinishing = finishing;
            job.NextReport = now + TaskReportSeconds;
            string name = Path.GetFileName(job.Data.OutputPath);

            // A progress of -1 shows the bar as indefinite: the last step reports nothing.
            Progress.Report(job.TaskId, finishing ? -1f : fraction, "Saving " + name + (finishing ? ": finishing the file" : ": writing"));
        }

        private static void FinishTask(SaveJob job, bool saved)
        {
            int id = job.TaskId;
            job.TaskId = -1;
            if (id < 0 || !Progress.Exists(id))
            {
                return;
            }

            string name = Path.GetFileName(job.Data.OutputPath);
            if (saved)
            {
                Progress.Report(id, 1f, "Saved " + name);
                Progress.Finish(id, Progress.Status.Succeeded);
            }
            else
            {
                Progress.SetDescription(id, "Saving " + name + " failed; the console says why");
                Progress.Finish(id, Progress.Status.Failed);
            }
        }

        // A save's task outlives a domain reload that went wrong before the save finished: it is dropped, and a save
        // still pending starts again with a task of its own. Read by id, since the item list is filled in later.
        private static void RemoveLeftoverTasks()
        {
            var leftover = new List<int>();
            int count = Progress.GetCount();
            for (int i = 0; i < count; i++)
            {
                int id = Progress.GetId(i);
                if (Progress.GetStatus(id) == Progress.Status.Running && Progress.GetName(id) == TaskName)
                {
                    leftover.Add(id);
                }
            }

            foreach (int id in leftover)
            {
                Progress.Remove(id);
            }
        }

        private static string SavedLine(SessionData data, Muxer.Plan plan)
        {
            var inv = CultureInfo.InvariantCulture;
            long frames = data.TotalFrames;
            long repeated = data.Segments.Sum(s => s.RepeatedFrames);
            long dropped = data.Segments.Sum(s => s.DroppedSamples);
            double duration = frames / (double)Math.Max(1, data.Fps);
            var line = new StringBuilder();
            line.Append("Saved ").Append(data.OutputPath).Append(": ").Append(duration.ToString("0.000", inv)).Append(" s, ");
            line.Append(frames).Append(" frames (").Append(repeated).Append(" repeated), ").Append(data.Segments.Count).Append(" part(s), ");
            line.Append(dropped).Append(" sound samples dropped");

            var padded = new List<string>();
            var mixes = new List<string>();
            for (int i = 0; i < data.Segments.Count; i++)
            {
                SegmentData segment = data.Segments[i];
                if (segment.PaddedSamples > 0 && segment.SampleRate > 0)
                {
                    padded.Add($"part {i + 1} {(segment.PaddedSamples * 1000.0 / segment.SampleRate).ToString("0", inv)} ms");
                }

                if (segment.InChannelsMin > 0 && (segment.InChannelsMin != segment.Channels || segment.InChannelsMax != segment.Channels))
                {
                    string range = segment.InChannelsMin == segment.InChannelsMax ? segment.InChannelsMin.ToString(inv) : segment.InChannelsMin + " to " + segment.InChannelsMax;
                    mixes.Add($"part {i + 1} got {range} channels from the mixer, recorded as {segment.Channels}");
                }
            }

            if (padded.Count > 0)
            {
                line.Append(", silence added to keep the sound in time: ").Append(string.Join(", ", padded));
            }

            line.Append('.');
            if (plan.Notes.Count > 0)
            {
                line.Append(" Sound: ").Append(string.Join("; ", plan.Notes)).Append('.');
            }

            if (mixes.Count > 0)
            {
                line.Append(' ').Append(string.Join("; ", mixes)).Append('.');
            }

            return line.ToString();
        }

        /// <summary>Joins the parts of a recording that was never saved (the Editor went down while it was open).</summary>
        internal static void SaveUnfinished(string folder)
        {
            if (!TryClaim(folder))
            {
                Debug.Log(LogPrefix + "That recording is already being recorded or saved: " + folder);
                return;
            }

            SessionData data = SessionData.Load(folder);
            if (data == null)
            {
                Debug.LogError(LogPrefix + "No readable session.json in " + folder);
                ReleaseFolder(folder);
                return;
            }

            foreach (SegmentData segment in data.Segments)
            {
                if (segment.Frames < 0)
                {
                    segment.Frames = Math.Max(0, Ffmpeg.CountVideoFrames(Path.Combine(folder, segment.VideoFile)));
                }

                if (segment.Samples < 0)
                {
                    string audio = segment.AudioFile == null ? null : Path.Combine(folder, segment.AudioFile);
                    segment.Samples = audio != null && File.Exists(audio) ? new FileInfo(audio).Length / (4L * Math.Max(1, segment.Channels)) : 0;
                }
            }

            data.Save(folder);
            StartSave(data, folder, false);
        }

        /// <summary>
        /// Looks for unfinished recordings on a background thread: the output folder may be on a drive that is slow to
        /// wake, and the Editor must not wait for it.
        /// </summary>
        internal static void RefreshUnfinished()
        {
            lock (FoldersLock)
            {
                if (scanning)
                {
                    scanAgain = true;
                    return;
                }

                scanning = true;
            }

            RecorderSettings settings = RecorderSettings.instance;
            var roots = new List<string> { Path.Combine(settings.ChosenDirectory, ".parts") };
            string fallbackParts = Path.Combine(RecorderSettings.FallbackDirectory, ".parts");
            if (!roots.Any(r => string.Equals(FolderKey(r), FolderKey(fallbackParts), StringComparison.OrdinalIgnoreCase)))
            {
                roots.Add(fallbackParts);
            }

            var thread = new System.Threading.Thread(() => ScanUnfinished(roots)) { IsBackground = true, Name = "N-GON Recorder scan" };
            thread.Start();
        }

        private static void ScanUnfinished(List<string> roots)
        {
            var found = new List<string>();
            try
            {
                foreach (string parts in roots)
                {
                    if (!Directory.Exists(parts))
                    {
                        continue;
                    }

                    foreach (string folder in Directory.GetDirectories(parts))
                    {
                        if (File.Exists(Path.Combine(folder, SessionData.FileName)))
                        {
                            found.Add(folder);
                        }
                    }
                }
            }
            catch (Exception)
            {
                // A drive that went away: nothing to offer.
            }

            lock (FoldersLock)
            {
                // Checked here, under the lock, so a folder claimed while the scan ran is never listed.
                unfinishedFolders = found.Where(f => !InUse.Contains(FolderKey(f))).ToList();
                unfinishedVersion++;
                scanning = false;
            }
        }

        private static void DeleteQuietly(string file)
        {
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }
            }
            catch (Exception)
            {
                // A leftover part is harmless.
            }
        }

        private static void DeleteFolderQuietly(string folder)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }

                string parent = Path.GetDirectoryName(folder);
                if (parent != null && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                {
                    Directory.Delete(parent);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning(LogPrefix + "Could not delete " + folder + ": " + e.Message);
            }
        }

        private static bool EnsureDriver()
        {
            if (!EditorApplication.isPlaying)
            {
                return false;
            }

            if (driver != null)
            {
                return true;
            }

            if (driverFailed)
            {
                return false;
            }

            var host = new GameObject("N-GON Recorder") { hideFlags = HideFlags.HideAndDontSave };
            Object.DontDestroyOnLoad(host);
            driver = host.AddComponent<CaptureHook>();
            if (driver == null)
            {
                // Tried once per Play: Unity has already said why.
                driverFailed = true;
                Object.DestroyImmediate(host);
                return false;
            }

            return true;
        }

        private static void DestroyDriver()
        {
            if (driver != null)
            {
                Object.DestroyImmediate(driver.gameObject);
            }

            driver = null;
            driverFailed = false;
        }

        private static void Notify(string text)
        {
            Type gameView = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
            if (gameView == null)
            {
                return;
            }

            foreach (Object window in Resources.FindObjectsOfTypeAll(gameView))
            {
                if (window is EditorWindow editorWindow && editorWindow != null)
                {
                    editorWindow.ShowNotification(new GUIContent(text), 1.0);
                }
            }
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange change)
        {
            RecorderSettings settings = RecorderSettings.instance;
            switch (change)
            {
                case PlayModeStateChange.EnteredPlayMode:
                    if (IsWindowOpen || active != null || settings.StartWhenPlayStarts)
                    {
                        EnsureDriver();
                    }

                    if (active != null || settings.StartWhenPlayStarts)
                    {
                        StartRecording();
                    }

                    break;
                case PlayModeStateChange.ExitingPlayMode:
                    try
                    {
                        if (active != null)
                        {
                            if (active.Open != null)
                            {
                                FinalizeSegment();
                            }

                            if (active != null)
                            {
                                if (settings.StopWhenPlayStops)
                                {
                                    StopRecording();
                                }
                                else
                                {
                                    Debug.Log(LogPrefix + "Recording paused; it continues at the next Play.");
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        Debug.LogException(e);
                    }
                    finally
                    {
                        DestroyDriver();
                        ReleaseCaptureTexture();
                    }

                    break;
            }
        }

        private static void OnPauseStateChanged(PauseState pause)
        {
            Segment segment = active?.Open;
            if (segment == null)
            {
                return;
            }

            if (pause == PauseState.Paused)
            {
                StopClock(segment);
            }
            else
            {
                StartClock(segment);
            }
        }

        private static void OnBeforeAssemblyReload()
        {
            try
            {
                if (active != null)
                {
                    if (active.Open != null)
                    {
                        FinalizeSegment();
                    }

                    if (active != null)
                    {
                        if (RecorderSettings.instance.StopWhenPlayStops)
                        {
                            string pending = SessionState.GetString(PendingSavesKey, "");
                            SessionState.SetString(PendingSavesKey, pending.Length > 0 ? pending + "\n" + active.Folder : active.Folder);
                            SessionState.EraseString(ActiveKey);
                        }

                        active = null;
                    }
                }

                WaitForSaves();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                DestroyDriver();
                ReleaseCaptureTexture();
            }
        }

        private static void OnQuitting()
        {
            try
            {
                if (active != null)
                {
                    if (active.Open != null)
                    {
                        FinalizeSegment();
                    }

                    if (active != null)
                    {
                        Recording recording = active;
                        active = null;
                        SessionState.EraseString(ActiveKey);
                        StartSave(recording.Data, recording.Folder, true);
                    }
                }

                WaitForSaves();
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        private static void WaitForSaves()
        {
            foreach (SaveJob job in Saves.ToArray())
            {
                job.Process.WaitForExit(QuitSaveTimeoutMs);
                CompleteSave(job);
            }
        }

        private static void Restore()
        {
            string pending = SessionState.GetString(PendingSavesKey, "");
            SessionState.EraseString(PendingSavesKey);
            foreach (string folder in pending.Split('\n'))
            {
                if (folder.Length == 0 || !TryClaim(folder))
                {
                    continue;
                }

                SessionData data = SessionData.Load(folder);
                if (data != null)
                {
                    StartSave(data, folder, false);
                }
                else
                {
                    ReleaseFolder(folder);
                }
            }

            string activeFolder = SessionState.GetString(ActiveKey, "");
            if (activeFolder.Length > 0)
            {
                SessionData data = SessionData.Load(activeFolder);
                if (data != null && TryClaim(activeFolder))
                {
                    active = new Recording { Data = data, Folder = activeFolder };
                }
                else
                {
                    SessionState.EraseString(ActiveKey);
                }
            }

            RefreshUnfinished();
        }

        private static void OnEditorUpdate()
        {
            for (int i = Saves.Count - 1; i >= 0; i--)
            {
                if (i < Saves.Count && Saves[i].Process.HasExited)
                {
                    CompleteSave(Saves[i]);
                }
            }

            foreach (SaveJob job in Saves)
            {
                ReportTask(job);
            }

            double now = EditorApplication.timeSinceStartup;
            if (now < nextWindowCheck)
            {
                return;
            }

            nextWindowCheck = now + WindowCheckSeconds;
            bool rescan;
            lock (FoldersLock)
            {
                rescan = scanAgain && !scanning;
                if (rescan)
                {
                    scanAgain = false;
                }
            }

            if (rescan)
            {
                RefreshUnfinished();
            }

            if (EditorApplication.isPlaying && driver == null && (active != null || IsWindowOpen))
            {
                EnsureDriver();
            }

            if (SessionState.GetBool(WindowOpenKey, false) && !EditorWindow.HasOpenInstances<RecorderWindow>() && !AnyWindowMaximized())
            {
                SessionState.SetBool(WindowOpenKey, false);
                if (active != null)
                {
                    Debug.Log(LogPrefix + "The Recorder window was closed: the recording is saved.");
                    StopRecording();
                }
            }
        }
    }
}