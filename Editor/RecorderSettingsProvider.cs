using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Ngon.Recorder
{
    /// <summary>Preferences > N-GON Recorder.</summary>
    internal static class RecorderSettingsProvider
    {
        internal const string SettingsPath = "Preferences/N-GON Recorder";

        [SettingsProvider]
        private static SettingsProvider Create()
        {
            return new SettingsProvider(SettingsPath, SettingsScope.User)
            {
                label = "N-GON Recorder",
                guiHandler = _ => Draw(),
                keywords = new HashSet<string> { "record", "recorder", "video", "ffmpeg", "fmod", "mp4", "capture" }
            };
        }

        private static void Draw()
        {
            RecorderSettings settings = RecorderSettings.instance;
            float labelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 200;
            EditorGUI.BeginChangeCheck();

            settings.OutputFolder = EditorGUILayout.TextField(new GUIContent("Output folder", "Blank for " + RecorderSettings.DefaultRoot + "\\<Product Name>. Otherwise an absolute path, or one relative to the project folder."), settings.OutputFolder);
            if (string.IsNullOrWhiteSpace(settings.OutputFolder))
            {
                EditorGUILayout.LabelField(" ", "Blank: " + RecorderSettings.DefaultFolder, EditorStyles.miniLabel);
            }

            settings.Fps = EditorGUILayout.IntSlider(new GUIContent("Frames per second"), settings.Fps, RecorderSettings.MinFps, RecorderSettings.MaxFps);
            settings.Encoder = (EncoderChoice)EditorGUILayout.EnumPopup(new GUIContent("Encoder", "Auto tries NVENC, then AMF, Quick Sync and x264."), settings.Encoder);
            settings.Quality = EditorGUILayout.IntSlider(new GUIContent("Quality", "Constant quality: lower is better and larger."), settings.Quality, 0, 51);
            settings.AudioBitrateKbps = EditorGUILayout.IntSlider(new GUIContent("Audio bitrate (kbps)"), settings.AudioBitrateKbps, 64, 512);
            settings.FfmpegPath = EditorGUILayout.TextField(new GUIContent("ffmpeg path", "Leave blank to find ffmpeg by itself: the WinGet install, then PATH."), settings.FfmpegPath);
            EditorGUILayout.Space(6);
            settings.StartWhenPlayStarts = EditorGUILayout.Toggle("Start recording when Play starts", settings.StartWhenPlayStarts);
            settings.StopWhenPlayStops = EditorGUILayout.Toggle("Stop recording when Play stops", settings.StopWhenPlayStops);

            if (EditorGUI.EndChangeCheck())
            {
                settings.SaveSettings();
            }

            EditorGUILayout.Space(10);
            string ffmpeg = Ffmpeg.FindFfmpeg();
            EditorGUILayout.LabelField("ffmpeg in use", ffmpeg ?? "not found (winget install Gyan.FFmpeg)");
            string output = settings.OutputDirectory;
            EditorGUILayout.LabelField("Saved to", output);
            if (!string.Equals(output, settings.ChosenDirectory, StringComparison.OrdinalIgnoreCase))
            {
                EditorGUILayout.HelpBox(settings.ChosenDirectory + " cannot be created on this machine, so recordings go to the project's Recordings folder.", MessageType.Info);
            }

            EditorGUIUtility.labelWidth = labelWidth;
        }
    }
}