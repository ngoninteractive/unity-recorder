using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using FMOD;
using Debug = UnityEngine.Debug;
using Thread = System.Threading.Thread;

namespace Ngon.Recorder
{
    /// <summary>
    /// Taps FMOD's final mix with a small DSP on the root master channel group, just before its fader, so the Game
    /// view's mute (the master bus's mute) does not silence the recording. Each part's sound goes through its own
    /// <see cref="SoundCapture"/>. The mixer-thread code allocates nothing, takes no locks and logs nothing.
    /// </summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class AudioTap
    {
        private const string DspName = "N-GON Recorder Tap";
        private const uint PluginSdkVersion = 110;

        // Kept in static fields: the mixer calls these through function pointers made from the delegates.
        private static readonly DSP_READ_CALLBACK ReadCallback = Read;
        private static readonly DSP_SHOULDIPROCESS_CALLBACK ShouldIProcessCallback = ShouldIProcess;

        private static DSP dsp;
        private static ChannelGroup master;
        private static bool attached;
        private static bool loggedChain;
        private static bool inputsIdle;
        private static SoundCapture current;

        /// <summary>The mixer's sample rate, channel count and speaker mode, from FMOD's software format.</summary>
        internal static bool TryGetFormat(FMOD.System core, out int sampleRate, out int channelCount, out SPEAKERMODE mode)
        {
            channelCount = 0;
            if (core.getSoftwareFormat(out sampleRate, out mode, out int rawSpeakers) != RESULT.OK)
            {
                return false;
            }

            channelCount = ChannelsOf(mode, rawSpeakers);
            return channelCount > 0;
        }

        private static int ChannelsOf(SPEAKERMODE mode, int rawSpeakers)
        {
            switch (mode)
            {
                case SPEAKERMODE.MONO:
                    return 1;
                case SPEAKERMODE.STEREO:
                    return 2;
                case SPEAKERMODE.QUAD:
                    return 4;
                case SPEAKERMODE.SURROUND:
                    return 5;
                case SPEAKERMODE._5POINT1:
                    return 6;
                case SPEAKERMODE._7POINT1:
                    return 8;
                case SPEAKERMODE._7POINT1POINT4:
                    return 12;
                case SPEAKERMODE.RAW:
                    return rawSpeakers;
                default:
                    return 2;
            }
        }

        /// <summary>
        /// Adds the tap to the root master channel group, just before its fader. Its input is mixed to the software
        /// format's channel count, so the tap sees the same layout it records.
        /// </summary>
        internal static bool Attach(FMOD.System core, int channels, SPEAKERMODE mode, out string problem)
        {
            problem = null;
            if (attached)
            {
                Detach();
            }

            var description = new DSP_DESCRIPTION
            {
                pluginsdkversion = PluginSdkVersion,
                name = new byte[32],
                version = 0x00010000,
                numinputbuffers = 1,
                numoutputbuffers = 1,
                read = ReadCallback,
                shouldiprocess = ShouldIProcessCallback
            };
            byte[] name = Encoding.ASCII.GetBytes(DspName);
            Array.Copy(name, description.name, Math.Min(name.Length, 31));

            RESULT result = core.getMasterChannelGroup(out master);
            if (result != RESULT.OK)
            {
                problem = "getMasterChannelGroup: " + result;
                return false;
            }

            result = core.createDSP(ref description, out dsp);
            if (result != RESULT.OK)
            {
                problem = "createDSP: " + result;
                return false;
            }

            result = dsp.setChannelFormat(0, channels, mode);
            if (result != RESULT.OK)
            {
                Debug.LogWarning(Recorder.LogPrefix + "Could not set the tap's channel format (" + result + "); the tap fits what it gets to " + channels + " channels.");
            }

            // Index 0 is the head of the chain, nearest the output; a higher index is earlier in the signal flow. The
            // fader's index + 1 is therefore just before the fader.
            int index = 0;
            if (master.getDSP(CHANNELCONTROL_DSP_INDEX.FADER, out DSP fader) == RESULT.OK && master.getDSPIndex(fader, out int faderIndex) == RESULT.OK)
            {
                index = faderIndex + 1;
            }

            result = master.addDSP(index, dsp);
            if (result != RESULT.OK)
            {
                dsp.release();
                dsp.clearHandle();
                problem = "addDSP: " + result;
                return false;
            }

            dsp.setActive(true);
            attached = true;
            if (!loggedChain)
            {
                loggedChain = true;
                Debug.Log(Recorder.LogPrefix + "FMOD master channel group, head (output) first: " + DescribeChain());
            }

            return true;
        }

        /// <summary>The master channel group's DSPs from the head (nearest the output) to the tail.</summary>
        internal static string DescribeChain()
        {
            if (!master.hasHandle() || master.getNumDSPs(out int count) != RESULT.OK)
            {
                return "(unavailable)";
            }

            var chain = new StringBuilder();
            for (int i = 0; i < count; i++)
            {
                if (master.getDSP(i, out DSP unit) != RESULT.OK)
                {
                    continue;
                }

                unit.getInfo(out string unitName, out _, out _, out _, out _);
                if (chain.Length > 0)
                {
                    chain.Append(" < ");
                }

                chain.Append(i).Append(' ').Append(unitName);
            }

            return chain.ToString();
        }

        /// <summary>Takes the tap out of the chain and releases it.</summary>
        internal static void Detach()
        {
            StopCapturing();
            if (!attached)
            {
                return;
            }

            attached = false;
            if (master.hasHandle())
            {
                master.removeDSP(dsp);
            }

            dsp.release();
            dsp.clearHandle();
            master.clearHandle();
        }

        /// <summary>Starts a part's sound file. Nothing is kept until <see cref="StartCapturing"/>.</summary>
        internal static SoundCapture BeginFile(string path, int sampleRate, int channels)
        {
            EndFile();
            var capture = new SoundCapture(path, sampleRate, channels);
            Volatile.Write(ref current, capture);
            return capture;
        }

        /// <summary>Stops capturing, writes what the ring still holds, closes the file and returns the part's capture.</summary>
        internal static SoundCapture EndFile()
        {
            SoundCapture capture = Interlocked.Exchange(ref current, null);
            capture?.Finish();
            return capture;
        }

        /// <summary>
        /// Keeps the mix from now on. <paramref name="timestamp"/> is the <see cref="Stopwatch"/> time the part's clock
        /// (re)started at; the sound is kept level with it.
        /// </summary>
        internal static void StartCapturing(long timestamp)
        {
            Volatile.Read(ref current)?.Start(timestamp);
        }

        /// <summary>Stops keeping the mix (Editor pause, the part's end).</summary>
        internal static void StopCapturing()
        {
            Volatile.Read(ref current)?.Stop();
        }

        [AOT.MonoPInvokeCallback(typeof(DSP_SHOULDIPROCESS_CALLBACK))]
        private static RESULT ShouldIProcess(ref DSP_STATE state, bool idle, uint length, CHANNELMASK mask, int inChannels, SPEAKERMODE mode)
        {
            // Always process, so silence is recorded too and the sound never loses time.
            inputsIdle = idle;
            return RESULT.OK;
        }

        [AOT.MonoPInvokeCallback(typeof(DSP_READ_CALLBACK))]
        private static unsafe RESULT Read(ref DSP_STATE state, IntPtr inBuffer, IntPtr outBuffer, uint length, int inChannels, ref int outChannels)
        {
            bool idle = inputsIdle;
            long bytes = (long)length * inChannels * 4;
            if (idle)
            {
                new Span<byte>(outBuffer.ToPointer(), (int)bytes).Clear();
            }
            else
            {
                Buffer.MemoryCopy(inBuffer.ToPointer(), outBuffer.ToPointer(), bytes, bytes);
            }

            outChannels = inChannels;
            Volatile.Read(ref current)?.Push((float*)inBuffer.ToPointer(), (int)length, inChannels, idle, Stopwatch.GetTimestamp());
            return RESULT.OK;
        }
    }

    /// <summary>
    /// One part's sound: a single-producer, single-consumer ring the mixer thread fills and a thread of its own that
    /// drains it into a raw 32-bit float file. The ring always holds the part's channel count, whatever the mixer
    /// delivers, and stays level with the part's clock: the time between the clock starting and the mixer's first
    /// block is filled with silence, and so is the time the mixer stood still (see <see cref="Padding"/>).
    /// </summary>
    internal sealed class SoundCapture
    {
        private const float RingSeconds = 4f;
        private const double StallSeconds = 0.5;
        private const double GapBlocks = 2.5;
        private const int SettleBlocks = 8;

        private readonly float[] ring;
        private readonly int mask;
        private readonly double framesPerTick;
        private readonly long stallFrames;
        private readonly FileStream file;
        private readonly Thread thread;

        // Shared between the mixer, the drain thread and the main thread.
        private long writeIndex;
        private long readIndex;
        private long droppedFloats;
        private long floatsWritten;
        private long paddedFrames;
        private long pendingAnchor;
        private volatile bool capturing;
        private volatile bool anchorPending;
        private volatile bool stopping;
        private int minInChannels;
        private int maxInChannels;
        private volatile string error;

        // The mixer thread's own.
        private long keptFrames;
        private long anchorKept;
        private long anchorTicks;
        private long lastBlockTicks;
        private long lastDeficit;
        private long deficitBefore;
        private int settleCountdown;
        private bool firstBlock;

        // The drain thread's own.
        private long silenceWritten;

        // The main thread's own.
        private bool finished;

        internal SoundCapture(string path, int sampleRate, int channels)
        {
            SampleRate = Math.Max(8000, sampleRate);
            Channels = Math.Max(1, channels);
            int capacity = 1;
            long wanted = (long)Math.Ceiling(SampleRate * Channels * RingSeconds);
            while (capacity < wanted)
            {
                capacity <<= 1;
            }

            ring = new float[capacity];
            mask = capacity - 1;
            framesPerTick = SampleRate / (double)Stopwatch.Frequency;
            stallFrames = (long)(SampleRate * StallSeconds);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
            file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
            thread = new Thread(DrainLoop) { IsBackground = true, Name = "N-GON Recorder audio writer" };
            thread.Start();
        }

        internal int SampleRate { get; }

        internal int Channels { get; }

        /// <summary>Samples per channel in the file.</summary>
        internal long SamplesWritten => Interlocked.Read(ref floatsWritten) / Channels;

        /// <summary>Samples per channel the ring could not take; silence of the same length is written in their place.</summary>
        internal long DroppedSamples => Interlocked.Read(ref droppedFloats) / Channels;

        /// <summary>Samples per channel of silence added to keep the sound level with the clock.</summary>
        internal long PaddedSamples => Interlocked.Read(ref paddedFrames);

        /// <summary>The fewest and most channels the mixer delivered in a block that was not idle (0 when none came).</summary>
        internal int MinInChannels => Volatile.Read(ref minInChannels);

        internal int MaxInChannels => Volatile.Read(ref maxInChannels);

        internal string Error => error;

        internal void Start(long timestamp)
        {
            Volatile.Write(ref pendingAnchor, timestamp);
            anchorPending = true;
            capturing = true;
        }

        internal void Stop()
        {
            capturing = false;
        }

        /// <summary>
        /// Called by the mixer thread with each block. <paramref name="timestamp"/> is the <see cref="Stopwatch"/> time
        /// the block came at.
        /// </summary>
        internal unsafe void Push(float* input, int length, int inChannels, bool idle, long timestamp)
        {
            if (!capturing)
            {
                return;
            }

            if (anchorPending)
            {
                anchorPending = false;
                anchorTicks = Volatile.Read(ref pendingAnchor);
                anchorKept = keptFrames;
                firstBlock = true;
            }

            if (!idle)
            {
                if (minInChannels == 0 || inChannels < minInChannels)
                {
                    Volatile.Write(ref minInChannels, inChannels);
                }

                if (inChannels > maxInChannels)
                {
                    Volatile.Write(ref maxInChannels, inChannels);
                }
            }

            long pad = Padding(length, timestamp);
            firstBlock = false;
            lastBlockTicks = timestamp;
            if (pad > 0)
            {
                WriteSilence(pad * Channels);
                keptFrames += pad;
                Interlocked.Add(ref paddedFrames, pad);
            }

            WriteBlock(input, length, inChannels, idle);
            keptFrames += length;
        }

        /// <summary>
        /// Frames of silence to put before a block. The deficit is how far the sound is behind the clock when a block
        /// comes, after that block's own silence. The first block after the clock (re)started fills the whole deficit.
        /// A block that comes more than <see cref="GapBlocks"/> blocks' time after the one before follows a stop in the
        /// mixer (it calls into managed code here, so an Editor garbage collection stops it for as long). A stop drains
        /// the audio device's buffer and the mixer then refills it in a quick burst, so the time lost for good is the
        /// stop less the refill: the deficit from before the stop is kept, and <see cref="SettleBlocks"/> blocks later,
        /// once the mixer has settled, what the deficit grew by since is filled, when that is more than a block. A stop
        /// while one is settling starts the count again from the same deficit. While nothing is settling, a deficit over
        /// <see cref="StallSeconds"/> is filled as a safety net. The slow drift of the audio device's clock against the
        /// system's is left alone: saving fits each part's sound to its video.
        /// </summary>
        private long Padding(int length, long timestamp)
        {
            long expected = anchorKept + (long)((timestamp - anchorTicks) * framesPerTick);
            long deficit = expected - keptFrames;
            long pad = 0;
            if (firstBlock)
            {
                settleCountdown = 0;
                pad = deficit;
            }
            else if ((timestamp - lastBlockTicks) * framesPerTick > length * GapBlocks)
            {
                if (settleCountdown == 0)
                {
                    deficitBefore = lastDeficit;
                }

                settleCountdown = SettleBlocks;
            }
            else if (settleCountdown > 0)
            {
                settleCountdown--;
                long lasting = deficit - deficitBefore;
                if (settleCountdown == 0 && lasting > length)
                {
                    pad = lasting;
                }
            }
            else if (deficit > stallFrames)
            {
                pad = deficit - length;
            }

            pad = Math.Max(0, pad);
            lastDeficit = deficit - pad;
            return pad;
        }

        private long Free(long write)
        {
            return ring.Length - (write - Volatile.Read(ref readIndex));
        }

        private void WriteSilence(long count)
        {
            long write = writeIndex;
            long fits = Math.Min(count, Free(write));
            for (long i = 0; i < fits; i++)
            {
                ring[(int)((write + i) & mask)] = 0f;
            }

            if (count > fits)
            {
                Interlocked.Add(ref droppedFloats, count - fits);
            }

            Volatile.Write(ref writeIndex, write + fits);
        }

        private unsafe void WriteBlock(float* input, int length, int inChannels, bool idle)
        {
            int channels = Channels;
            long count = (long)length * channels;
            long write = writeIndex;
            if (Free(write) < count)
            {
                Interlocked.Add(ref droppedFloats, count);
                return;
            }

            if (idle || inChannels <= 0)
            {
                for (long i = 0; i < count; i++)
                {
                    ring[(int)((write + i) & mask)] = 0f;
                }
            }
            else if (inChannels == channels)
            {
                int offset = (int)(write & mask);
                int first = (int)Math.Min(count, ring.Length - offset);
                fixed (float* destination = ring)
                {
                    Buffer.MemoryCopy(input, destination + offset, (long)first * 4, (long)first * 4);
                    Buffer.MemoryCopy(input + first, destination, (count - first) * 4, (count - first) * 4);
                }
            }
            else
            {
                // One input channel goes to every channel; more are cut to the first ones; fewer leave the rest silent.
                for (int frame = 0; frame < length; frame++)
                {
                    float* source = input + (long)frame * inChannels;
                    long target = write + (long)frame * channels;
                    for (int channel = 0; channel < channels; channel++)
                    {
                        float value = inChannels == 1 ? source[0] : channel < inChannels ? source[channel] : 0f;
                        ring[(int)((target + channel) & mask)] = value;
                    }
                }
            }

            Volatile.Write(ref writeIndex, write + count);
        }

        private void DrainLoop()
        {
            var bytes = new byte[1 << 18];
            int chunk = bytes.Length / 4;
            while (true)
            {
                bool last = stopping;
                long dropped = Interlocked.Read(ref droppedFloats);
                long end = Volatile.Read(ref writeIndex);
                long start = Volatile.Read(ref readIndex);
                try
                {
                    while (start < end)
                    {
                        int offset = (int)(start & mask);
                        int count = (int)Math.Min(Math.Min(end - start, ring.Length - offset), chunk);
                        Buffer.BlockCopy(ring, offset * 4, bytes, 0, count * 4);
                        file.Write(bytes, 0, count * 4);
                        start += count;
                        Volatile.Write(ref readIndex, start);
                        Interlocked.Add(ref floatsWritten, count);
                    }

                    // Values the ring had to drop are replaced by silence, so the sound keeps its length.
                    long silence = dropped - silenceWritten;
                    if (silence > 0)
                    {
                        Array.Clear(bytes, 0, bytes.Length);
                        while (silence > 0)
                        {
                            int count = (int)Math.Min(silence, chunk);
                            file.Write(bytes, 0, count * 4);
                            silence -= count;
                            silenceWritten += count;
                            Interlocked.Add(ref floatsWritten, count);
                        }
                    }
                }
                catch (Exception e)
                {
                    error = error ?? e.Message;
                    Volatile.Write(ref readIndex, end);
                }

                if (last)
                {
                    return;
                }

                Thread.Sleep(10);
            }
        }

        /// <summary>Stops capturing, writes what the ring still holds and closes the file.</summary>
        internal void Finish()
        {
            if (finished)
            {
                return;
            }

            finished = true;
            capturing = false;
            stopping = true;
            if (!thread.Join(30000))
            {
                error = error ?? "the sound writer did not finish";
            }

            try
            {
                file.Flush();
                file.Dispose();
            }
            catch (Exception e)
            {
                error = error ?? e.Message;
            }
        }
    }
}