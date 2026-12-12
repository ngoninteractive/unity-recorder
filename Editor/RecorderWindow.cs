using System;
using System.Diagnostics;
using System.IO;
using UnityEditor;
using UnityEngine;

namespace Ngon.Recorder
{
    /// <summary>
    /// The Recorder's window. The Start and Stop keys work only while it is open, docked or floating. Closing it saves a
    /// running or paused recording.
    /// </summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class RecorderWindow : EditorWindow
    {
        private const double SlideSeconds = 1.5;

        private static readonly Color SlideColor = new Color(0.26f, 0.52f, 0.9f, 0.85f);

        private static GUIStyle stateStyle;
        private static GUIStyle barTextStyle;

        private int unfinishedSeen = -1;
        private RecorderState paintedState;

        [MenuItem("Window/N-GON Recorder")]
        private static void Open()
        {
            var window = GetWindow<RecorderWindow>();
            window.titleContent = new GUIContent("N-GON Recorder");
            window.minSize = new Vector2(260, 200);
            window.Show();
        }

        private void OnEnable()
        {
            titleContent = new GUIContent("N-GON Recorder");
            Recorder.OnWindowEnabled();
            Recorder.Saved += OnSaved;
        }

        private void OnDisable()
        {
            Recorder.Saved -= OnSaved;
        }

        private void OnSaved(string path)
        {
            Repaint();
        }

        private void OnFocus()
        {
            Recorder.RefreshUnfinished();
        }

        private void OnInspectorUpdate()
        {
            int version = Recorder.UnfinishedVersion;
            RecorderState state = Recorder.State;
            if (state != RecorderState.Idle || state != paintedState || version != unfinishedSeen)
            {
                unfinishedSeen = version;
                paintedState = state;
                Repaint();
            }
        }

        private void OnGUI()
        {
            if (stateStyle == null)
            {
                stateStyle = new GUIStyle(EditorStyles.boldLabel) { fontSize = 14 };
            }

            RecorderSettings settings = RecorderSettings.instance;
            RecorderState state = Recorder.State;

            EditorGUILayout.Space(4);
            EditorGUILayout.LabelField(StateText(state), stateStyle, GUILayout.Height(20));
            DrawSave();

            using (new EditorGUILayout.HorizontalScope())
            {
                if (state == RecorderState.Recording)
                {
                    if (GUILayout.Button("Stop", GUILayout.Height(26)))
                    {
                        Recorder.StopRecording();
                    }
                }
                else if (state == RecorderState.Paused)
                {
                    using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying))
                    {
                        if (GUILayout.Button(new GUIContent("Continue", "Continues the recording in this Play session."), GUILayout.Height(26)))
                        {
                            Recorder.StartRecording();
                        }
                    }

                    if (GUILayout.Button(new GUIContent("Stop", "Saves the paused recording."), GUILayout.Height(26)))
                    {
                        Recorder.StopRecording();
                    }
                }
                else
                {
                    using (new EditorGUI.DisabledScope(!EditorApplication.isPlaying))
                    {
                        if (GUILayout.Button(new GUIContent("Start", EditorApplication.isPlaying ? "" : "Recording starts in Play Mode."), GUILayout.Height(26)))
                        {
                            Recorder.StartRecording();
                        }
                    }
                }
            }

            EditorGUILayout.Space(6);
            EditorGUI.BeginChangeCheck();
            bool startOnPlay = EditorGUILayout.ToggleLeft("Start recording when Play starts", settings.StartWhenPlayStarts);
            bool stopOnStop = EditorGUILayout.ToggleLeft("Stop recording when Play stops", settings.StopWhenPlayStops);
            if (EditorGUI.EndChangeCheck())
            {
                settings.StartWhenPlayStarts = startOnPlay;
                settings.StopWhenPlayStops = stopOnStop;
                settings.SaveSettings();
            }

            EditorGUILayout.Space(6);
            Vector2Int size = Recorder.RecordedSize;
            EditorGUILayout.LabelField("Keys", $"Start {RecorderKeys.StartLabel}, Stop {RecorderKeys.StopLabel}");
            EditorGUILayout.LabelField("Records", size.x > 0 ? $"{size.x} x {size.y} at {settings.ClampedFps} fps" : "the Game view's size");

            string last = Recorder.LastSavedPath;
            if (last != null)
            {
                EditorGUILayout.Space(6);
                EditorGUILayout.LabelField("Last saved", Path.GetFileName(last));
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Open"))
                    {
                        OpenFile(last);
                    }

                    if (GUILayout.Button("Show in Explorer"))
                    {
                        EditorUtility.RevealInFinder(last);
                    }
                }
            }

            foreach (string folder in Recorder.Unfinished)
            {
                EditorGUILayout.Space(6);
                EditorGUILayout.HelpBox("An unfinished recording was found: " + Path.GetFileName(folder), MessageType.Info);
                using (new EditorGUILayout.HorizontalScope())
                {
                    if (GUILayout.Button("Save unfinished recording"))
                    {
                        Recorder.SaveUnfinished(folder);
                        GUIUtility.ExitGUI();
                    }

                    if (GUILayout.Button("Show Files"))
                    {
                        EditorUtility.RevealInFinder(Path.Combine(folder, SessionData.FileName));
                    }
                }
            }

            EditorGUILayout.Space(6);
            using (new EditorGUILayout.HorizontalScope())
            {
                if (GUILayout.Button("Open Recordings Folder"))
                {
                    string folder = settings.OutputDirectory;
                    Directory.CreateDirectory(folder);
                    OpenFile(folder);
                }

                if (GUILayout.Button("Preferences"))
                {
                    SettingsService.OpenUserPreferences(RecorderSettingsProvider.SettingsPath);
                }
            }
        }

        // The file being saved and how far it is. A save can also run while the next recording does.
        private static void DrawSave()
        {
            if (!Recorder.TryGetSave(out string fileName, out float fraction, out bool finishing))
            {
                return;
            }

            EditorGUILayout.LabelField(fileName, EditorStyles.miniLabel);
            Rect bar = GUILayoutUtility.GetRect(0f, 20f, GUILayout.ExpandWidth(true));
            if (finishing)
            {
                DrawSlidingBar(bar, "Finishing the file");
            }
            else
            {
                EditorGUI.ProgressBar(bar, fraction, "Writing " + Mathf.FloorToInt(fraction * 100f) + "%");
            }

            EditorGUILayout.Space(4);
        }

        // An indefinite bar, a block sliding across it: ffmpeg says nothing about how far its last step is.
        private static void DrawSlidingBar(Rect rect, string text)
        {
            if (barTextStyle == null)
            {
                barTextStyle = new GUIStyle(EditorStyles.label) { alignment = TextAnchor.MiddleCenter };
            }

            EditorGUI.ProgressBar(rect, 0f, "");
            float width = rect.width * 0.3f;
            float phase = (float)(EditorApplication.timeSinceStartup % SlideSeconds / SlideSeconds);
            float left = rect.x - width + (rect.width + width) * phase;
            Rect block = Rect.MinMaxRect(Mathf.Max(rect.x + 1f, left), rect.y + 1f, Mathf.Min(rect.xMax - 1f, left + width), rect.yMax - 1f);
            if (block.width > 0f)
            {
                EditorGUI.DrawRect(block, SlideColor);
            }

            GUI.Label(rect, text, barTextStyle);
        }

        private static string StateText(RecorderState state)
        {
            switch (state)
            {
                case RecorderState.Recording:
                    return "Recording " + Clock(Recorder.RecordedSeconds) + (Recorder.IsEditorPausedWhileRecording ? " (Editor paused)" : "");
                case RecorderState.Paused:
                    return EditorApplication.isPlaying ? "Paused" : "Paused, continues at next Play";
                case RecorderState.Saving:
                    return "Saving...";
                default:
                    return "Idle";
            }
        }

        private static string Clock(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
            return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{time.Minutes:00}:{time.Seconds:00}";
        }

        private static void OpenFile(string path)
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogWarning(Recorder.LogPrefix + "Could not open " + path + ": " + e.Message);
            }
        }
    }
}