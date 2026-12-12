using System;
using System.Collections;
using UnityEngine;

namespace Ngon.Recorder
{
    // Unity refuses to add a MonoBehaviour whose script asset is in an Editor assembly. This file's script asset is this
    // empty class, so CaptureHook below has none and can be added to a GameObject in Play.
    internal sealed class CaptureDriver
    {
    }

    /// <summary>
    /// Lives on a hidden object during Play: reads the Recorder's keys each frame (the Shortcut Manager does not fire
    /// while the Game view has focus) and captures the picture at the end of each frame.
    /// </summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [AddComponentMenu("")]
    internal sealed class CaptureHook : MonoBehaviour
    {
        private static readonly WaitForEndOfFrame EndOfFrame = new WaitForEndOfFrame();

        private bool reported;

        private void OnEnable()
        {
            StartCoroutine(CaptureLoop());
        }

        private void Update()
        {
            try
            {
                RecorderKeys.Poll();
            }
            catch (Exception e)
            {
                Report(e);
            }
        }

        // An exception must not end the coroutine, or nothing more would be captured this Play.
        private IEnumerator CaptureLoop()
        {
            while (true)
            {
                yield return EndOfFrame;
                try
                {
                    Recorder.OnEndOfFrame();
                }
                catch (Exception e)
                {
                    Report(e);
                }
            }
        }

        private void Report(Exception e)
        {
            if (reported)
            {
                return;
            }

            reported = true;
            Debug.LogError(Recorder.LogPrefix + "A frame failed and the capture goes on; this is reported once per Play.");
            Debug.LogException(e);
        }
    }
}