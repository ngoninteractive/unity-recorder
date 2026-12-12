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
        private static GUIStyle stateStyle;

        private int unfinishedSeen = -1;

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
            if (Recorder.State != RecorderState.Idle || version != unfinishedSeen)
            {
                unfinishedSeen = version;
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