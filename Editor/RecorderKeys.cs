using System.Linq;
using UnityEditor;
using UnityEditor.ShortcutManagement;
using UnityEngine;
#if NGON_RECORDER_INPUT_SYSTEM
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
#endif

namespace Ngon.Recorder
{
    /// <summary>
    /// The Start and Stop keys: Shortcut Manager shortcuts (rebindable in Edit > Shortcuts), also read through the Input
    /// System during Play, where the Game view takes the keys. Start and Stop do nothing when repeated, so a press both
    /// paths see is harmless.
    /// </summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class RecorderKeys
    {
        internal const string StartId = "N-GON Recorder/Start Recording";
        internal const string StopId = "N-GON Recorder/Stop Recording";

        private static bool cached;
        private static KeyCombination start;
        private static KeyCombination stop;

        [Shortcut(StartId, KeyCode.F8)]
        private static void StartShortcut()
        {
            Recorder.HandleStartKey();
        }

        [Shortcut(StopId, KeyCode.F9)]
        private static void StopShortcut()
        {
            Recorder.HandleStopKey();
        }

        internal static string StartLabel => Label(StartId);

        internal static string StopLabel => Label(StopId);

        private static string Label(string id)
        {
            ShortcutBinding binding = ShortcutManager.instance.GetShortcutBinding(id);
            string text = binding.ToString();
            return string.IsNullOrEmpty(text) ? "none" : text;
        }

        private static KeyCombination First(string id)
        {
            return ShortcutManager.instance.GetShortcutBinding(id).keyCombinationSequence.FirstOrDefault();
        }

        private static void Refresh()
        {
            start = First(StartId);
            stop = First(StopId);
            if (!cached)
            {
                cached = true;
                ShortcutManager.instance.shortcutBindingChanged += _ => Refresh();
                ShortcutManager.instance.activeProfileChanged += _ => Refresh();
            }
        }

        /// <summary>Checks the keys through the Input System. Called every frame in Play.</summary>
        internal static void Poll()
        {
#if NGON_RECORDER_INPUT_SYSTEM
            Keyboard keyboard = Keyboard.current;
            if (keyboard == null)
            {
                return;
            }

            if (!cached)
            {
                Refresh();
            }

            if (WasPressed(keyboard, start))
            {
                Recorder.HandleStartKey();
            }

            if (WasPressed(keyboard, stop))
            {
                Recorder.HandleStopKey();
            }
#endif
        }

#if NGON_RECORDER_INPUT_SYSTEM
        private static bool WasPressed(Keyboard keyboard, KeyCombination combination)
        {
            Key key = ToKey(combination.keyCode);
            if (key == Key.None)
            {
                return false;
            }

            KeyControl control = keyboard[key];
            if (control == null || !control.wasPressedThisFrame)
            {
                return false;
            }

            ShortcutModifiers modifiers = combination.modifiers;
            bool wantsAction = (modifiers & ShortcutModifiers.Action) != 0;
            bool wantsControl = (modifiers & ShortcutModifiers.Control) != 0;
            bool ctrl = keyboard.ctrlKey.isPressed;
            bool modifiersMatch = keyboard.altKey.isPressed == ((modifiers & ShortcutModifiers.Alt) != 0)
                && keyboard.shiftKey.isPressed == ((modifiers & ShortcutModifiers.Shift) != 0);
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                bool command = keyboard.leftMetaKey.isPressed || keyboard.rightMetaKey.isPressed;
                return modifiersMatch && command == wantsAction && ctrl == wantsControl;
            }

            // Action is Ctrl outside macOS.
            return modifiersMatch && ctrl == (wantsAction || wantsControl);
        }

        private static Key ToKey(KeyCode code)
        {
            if (code >= KeyCode.A && code <= KeyCode.Z)
            {
                return Key.A + (code - KeyCode.A);
            }

            if (code >= KeyCode.Alpha0 && code <= KeyCode.Alpha9)
            {
                return code == KeyCode.Alpha0 ? Key.Digit0 : Key.Digit1 + (code - KeyCode.Alpha1);
            }

            if (code >= KeyCode.Keypad0 && code <= KeyCode.Keypad9)
            {
                return Key.Numpad0 + (code - KeyCode.Keypad0);
            }

            if (code >= KeyCode.F1 && code <= KeyCode.F12)
            {
                return Key.F1 + (code - KeyCode.F1);
            }

            switch (code)
            {
                case KeyCode.Space:
                    return Key.Space;
                case KeyCode.Return:
                    return Key.Enter;
                case KeyCode.KeypadEnter:
                    return Key.NumpadEnter;
                case KeyCode.Escape:
                    return Key.Escape;
                case KeyCode.Tab:
                    return Key.Tab;
                case KeyCode.Backspace:
                    return Key.Backspace;
                case KeyCode.Insert:
                    return Key.Insert;
                case KeyCode.Delete:
                    return Key.Delete;
                case KeyCode.Home:
                    return Key.Home;
                case KeyCode.End:
                    return Key.End;
                case KeyCode.PageUp:
                    return Key.PageUp;
                case KeyCode.PageDown:
                    return Key.PageDown;
                case KeyCode.UpArrow:
                    return Key.UpArrow;
                case KeyCode.DownArrow:
                    return Key.DownArrow;
                case KeyCode.LeftArrow:
                    return Key.LeftArrow;
                case KeyCode.RightArrow:
                    return Key.RightArrow;
                case KeyCode.Pause:
                    return Key.Pause;
                case KeyCode.ScrollLock:
                    return Key.ScrollLock;
                case KeyCode.Print:
                    return Key.PrintScreen;
                case KeyCode.BackQuote:
                    return Key.Backquote;
                case KeyCode.Minus:
                    return Key.Minus;
                case KeyCode.Equals:
                    return Key.Equals;
                case KeyCode.LeftBracket:
                    return Key.LeftBracket;
                case KeyCode.RightBracket:
                    return Key.RightBracket;
                case KeyCode.Backslash:
                    return Key.Backslash;
                case KeyCode.Semicolon:
                    return Key.Semicolon;
                case KeyCode.Quote:
                    return Key.Quote;
                case KeyCode.Comma:
                    return Key.Comma;
                case KeyCode.Period:
                    return Key.Period;
                case KeyCode.Slash:
                    return Key.Slash;
                default:
                    return Key.None;
            }
        }
#endif
    }
}