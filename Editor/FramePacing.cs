using System;

namespace Ngon.Recorder
{
    /// <summary>
    /// How many video frames a part owes at a given moment, and how a new capture pays them. The video runs on the
    /// part's clock at a fixed frame rate: frame n covers the time from n / fps.
    /// </summary>
    internal static class FramePacing
    {
        /// <summary>Frames due at the end of a frame captured <paramref name="seconds"/> into the part.</summary>
        internal static long Due(double seconds, int fps, long queued)
        {
            return (long)Math.Floor(seconds * fps) + 1 - queued;
        }

        /// <summary>
        /// Splits <paramref name="due"/> frames between the frame already queued and the one just captured. The new
        /// picture belongs to now, so the slots before now repeat the previous frame and the new one takes a single
        /// slot. A part's first picture has nothing before it and fills every slot.
        /// </summary>
        internal static void Split(long due, bool hasPrevious, out long repeatPrevious, out long newFrame)
        {
            if (due <= 0)
            {
                repeatPrevious = 0;
                newFrame = 0;
                return;
            }

            repeatPrevious = hasPrevious ? due - 1 : 0;
            newFrame = hasPrevious ? 1 : due;
        }

        /// <summary>The frame count a part ends with: its clock's time in frames, so its video lasts as long as it ran.</summary>
        internal static long AtEnd(double seconds, int fps)
        {
            return (long)Math.Round(seconds * fps);
        }
    }
}