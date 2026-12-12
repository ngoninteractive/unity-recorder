using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Debug = UnityEngine.Debug;

namespace Ngon.Recorder
{
    /// <summary>
    /// One segment's video: each submitted picture is converted to NV12 on the GPU, read back without waiting, and
    /// written to ffmpeg's stdin by a background thread as many times as its repeat count says.
    /// </summary>
#if UNITY_6000_7_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal sealed class VideoPipeline : IDisposable
    {
        internal const string ShaderPath = "Packages/com.ngoninteractive.recorder/Editor/Shaders/Nv12.shader";

        private const int MaxInFlight = 8;
        private const int MaxWriterQueue = 30;
        private const double BacklogWarnSeconds = 3.0;
        private const double StuckSeconds = 60.0;
        private const int ExitTimeoutMs = 120000;

        private static readonly int ParamsId = Shader.PropertyToID("_Params");
        private static readonly int SourceScaleId = Shader.PropertyToID("_SourceScale");

        private sealed class Frame
        {
            public int Repeat;
            public byte[] Data;
            public bool Done;
            public bool Failed;
            public AsyncGPUReadbackRequest Request;
        }

        private readonly int frameBytes;
        private readonly RenderTexture target;
        private readonly Material material;
        private readonly FfmpegProcess ffmpeg;
        private readonly Thread writer;
        private readonly LinkedList<Frame> inFlight = new LinkedList<Frame>();
        private readonly Queue<Frame> writeQueue = new Queue<Frame>();
        private readonly Stack<byte[]> pool = new Stack<byte[]>();

        private Frame held;
        private int carry;
        private bool finishing;
        private bool finished;
        private bool warnedResize;
        private bool warnedBacklog;
        private volatile string error;
        private long framesWritten;
        private long repeatedFrames;
        private long firstWriteTicks;

        internal VideoPipeline(string ffmpegPath, EncoderChoice encoder, int quality, int width, int height, int fps, string outputFile)
        {
            if (width < 2 || height < 2 || width % 2 != 0 || height % 2 != 0)
            {
                throw new ArgumentException($"The video size must be even: {width}x{height}.");
            }

            Width = width;
            Height = height;
            Fps = fps;
            OutputFile = outputFile;
            frameBytes = width * height * 3 / 2;

            var shader = AssetDatabase.LoadAssetAtPath<Shader>(ShaderPath);
            if (shader == null || !shader.isSupported)
            {
                throw new InvalidOperationException("The NV12 shader is missing or not supported: " + ShaderPath);
            }

            try
            {
                material = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                target = new RenderTexture(width, height * 3 / 2, 0, GraphicsFormat.R8_UNorm)
                {
                    name = "N-GON Recorder NV12",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point,
                    useMipMap = false,
                    autoGenerateMips = false
                };
                target.Create();

                Directory.CreateDirectory(Path.GetDirectoryName(outputFile) ?? ".");
                ffmpeg = new FfmpegProcess(ffmpegPath, Ffmpeg.SegmentArguments(encoder, quality, width, height, fps, outputFile), true);
                writer = new Thread(WriteLoop) { IsBackground = true, Name = "N-GON Recorder video writer" };
                writer.Start();
            }
            catch (Exception)
            {
                ReleaseGpu();
                ffmpeg?.Kill();
                ffmpeg?.Dispose();
                throw;
            }
        }

        internal int Width { get; }

        internal int Height { get; }

        internal int Fps { get; }

        internal string OutputFile { get; }

        /// <summary>Frames accounted for so far, repeats included: what the segment's length will be.</summary>
        internal long FramesQueued { get; private set; }

        internal long FramesWritten => Interlocked.Read(ref framesWritten);

        /// <summary>Written frames that repeat the one before them.</summary>
        internal long RepeatedFrames => Interlocked.Read(ref repeatedFrames);

        internal int FailedReadbacks { get; private set; }

        /// <summary>Frames queued but not yet written to ffmpeg, repeats included.</summary>
        internal long PendingFrames => FramesQueued - FramesWritten;

        /// <summary>Set when ffmpeg or the writer failed; the segment cannot go on.</summary>
        internal string Error => error;

        internal string StderrTail => ffmpeg.StderrTail;

        /// <summary>True when the GPU or the writer is behind: capture nothing and extend the last frame instead.</summary>
        internal bool Congested
        {
            get
            {
                if (inFlight.Count > MaxInFlight)
                {
                    return true;
                }

                lock (writeQueue)
                {
                    return writeQueue.Count > MaxWriterQueue;
                }
            }
        }

        /// <summary>
        /// Converts <paramref name="source"/> and queues it to be written <paramref name="repeat"/> times.
        /// <paramref name="topRowFirst"/> says whether the source's v = 0 row is the top of the picture.
        /// </summary>
        internal void Submit(Texture source, int repeat, bool topRowFirst)
        {
            if (finishing || repeat <= 0)
            {
                return;
            }

            int sourceWidth = source.width;
            int sourceHeight = source.height;
            bool cropX = sourceWidth == Width || sourceWidth == Width + 1;
            bool cropY = sourceHeight == Height || sourceHeight == Height + 1;
            if ((!cropX || !cropY) && !warnedResize)
            {
                warnedResize = true;
                Debug.LogWarning($"[N-GON Recorder] The game's picture is now {sourceWidth}x{sourceHeight}; it is scaled into the recording's {Width}x{Height}.");
            }

            bool decode = QualitySettings.activeColorSpace == ColorSpace.Linear && IsSrgb(source);
            material.SetVector(ParamsId, new Vector4(Width, Height, decode ? 1f : 0f, topRowFirst ? 1f : 0f));
            material.SetVector(SourceScaleId, new Vector4(cropX ? 1f / sourceWidth : 1f / Width, cropY ? 1f / sourceHeight : 1f / Height, 0f, 0f));

            RenderTexture previous = RenderTexture.active;
            Graphics.Blit(source, target, material);
            RenderTexture.active = previous;

            var frame = new Frame { Repeat = repeat };
            inFlight.AddLast(frame);
            FramesQueued += repeat;
            frame.Request = AsyncGPUReadback.Request(target, 0, request => OnReadback(frame, request));
            WarnOnBacklog();
        }

        private void WarnOnBacklog()
        {
            if (!warnedBacklog && PendingFrames > BacklogWarnSeconds * Fps)
            {
                warnedBacklog = true;
                Debug.LogWarning(Recorder.LogPrefix + $"The encoder cannot keep up ({PendingFrames} frames waiting); saving will take longer.");
            }
        }

        /// <summary>Adds <paramref name="repeat"/> more copies of the last frame queued.</summary>
        internal void ExtendLast(int repeat)
        {
            if (finished || repeat <= 0)
            {
                return;
            }

            FramesQueued += repeat;
            if (inFlight.Last != null)
            {
                inFlight.Last.Value.Repeat += repeat;
            }
            else if (held != null)
            {
                held.Repeat += repeat;
            }
            else
            {
                carry += repeat;
            }

            WarnOnBacklog();
        }

        private static bool IsSrgb(Texture texture)
        {
            return GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat);
        }

        private void OnReadback(Frame frame, AsyncGPUReadbackRequest request)
        {
            if (frame.Done || finished)
            {
                return;
            }

            Take(frame, request);
            Drain();
        }

        private void Take(Frame frame, AsyncGPUReadbackRequest request)
        {
            frame.Done = true;
            if (request.hasError)
            {
                frame.Failed = true;
                return;
            }

            var data = request.GetData<byte>();
            if (data.Length != frameBytes)
            {
                frame.Failed = true;
                return;
            }

            frame.Data = Rent();
            data.CopyTo(frame.Data);
        }

        // Readbacks finish in order, but this does not rely on it: frames leave in the order they were submitted. The
        // newest good frame is held back so a failed readback or a late extension can still add to its count.
        private void Drain()
        {
            while (inFlight.First != null && inFlight.First.Value.Done)
            {
                Frame frame = inFlight.First.Value;
                inFlight.RemoveFirst();
                if (frame.Failed)
                {
                    FailedReadbacks++;
                    if (held != null)
                    {
                        held.Repeat += frame.Repeat;
                    }
                    else
                    {
                        carry += frame.Repeat;
                    }

                    continue;
                }

                frame.Repeat += carry;
                carry = 0;
                if (held != null)
                {
                    Enqueue(held);
                }

                held = frame;
            }
        }

        private void Enqueue(Frame frame)
        {
            lock (writeQueue)
            {
                writeQueue.Enqueue(frame);
                Monitor.Pulse(writeQueue);
            }
        }

        private byte[] Rent()
        {
            lock (pool)
            {
                if (pool.Count > 0)
                {
                    return pool.Pop();
                }
            }

            return new byte[frameBytes];
        }

        private void Return(byte[] buffer)
        {
            if (buffer == null)
            {
                return;
            }

            lock (pool)
            {
                pool.Push(buffer);
            }
        }

        private void WriteLoop()
        {
            Stream input = ffmpeg.Input;
            while (true)
            {
                Frame frame;
                lock (writeQueue)
                {
                    while (writeQueue.Count == 0 && !finishing)
                    {
                        Monitor.Wait(writeQueue);
                    }

                    if (writeQueue.Count == 0)
                    {
                        return;
                    }

                    frame = writeQueue.Dequeue();
                }

                if (error == null)
                {
                    try
                    {
                        if (Interlocked.Read(ref firstWriteTicks) == 0)
                        {
                            Interlocked.Exchange(ref firstWriteTicks, Stopwatch.GetTimestamp());
                        }

                        for (int i = 0; i < frame.Repeat; i++)
                        {
                            input.Write(frame.Data, 0, frameBytes);
                            Interlocked.Increment(ref framesWritten);
                        }

                        Interlocked.Add(ref repeatedFrames, frame.Repeat - 1);
                    }
                    catch (Exception e)
                    {
                        error = "writing to ffmpeg failed: " + e.Message;
                    }
                }

                Return(frame.Data);
            }
        }

        /// <summary>
        /// Ends the segment: waits for the readbacks still in flight, writes what is queued, closes ffmpeg's input and
        /// waits for it to finish the file. Returns ffmpeg's exit code, or null if it had to be killed.
        /// </summary>
        internal int? Finish()
        {
            if (finished)
            {
                return ffmpeg.HasExited ? ffmpeg.ExitCode : (int?)null;
            }

            var waiting = new List<Frame>(inFlight);
            foreach (Frame frame in waiting)
            {
                if (frame.Done)
                {
                    continue;
                }

                frame.Request.WaitForCompletion();
                if (!frame.Done)
                {
                    Take(frame, frame.Request);
                }
            }

            Drain();
            finished = true;
            if (held != null)
            {
                held.Repeat += carry;
                carry = 0;
                Enqueue(held);
                held = null;
            }

            lock (writeQueue)
            {
                finishing = true;
                Monitor.PulseAll(writeQueue);
            }

            WaitForWriter();

            ffmpeg.CloseInput();
            int? exit = ffmpeg.WaitForExit(ExitTimeoutMs);
            if (exit == null)
            {
                ffmpeg.Kill();
                error = error ?? "ffmpeg did not finish the segment in time";
            }
            else if (exit.Value != 0)
            {
                error = error ?? "ffmpeg exited with code " + exit.Value;
            }

            return exit;
        }

        // Waits as long as the writer keeps making progress: a slow encoder only makes the wait longer. It gives up when
        // nothing has been written for a minute, or when the time the backlog should take at the rate measured so far
        // has run out twice over, plus a minute.
        private void WaitForWriter()
        {
            var watch = Stopwatch.StartNew();
            long pendingAtStart = PendingFrames;
            double rate = WriteRate();
            double budget = pendingAtStart / Math.Max(rate, 1.0) * 2.0 + StuckSeconds;
            long lastWritten = FramesWritten;
            double lastProgress = 0;
            bool showing = false;
            try
            {
                while (!writer.Join(250))
                {
                    double now = watch.Elapsed.TotalSeconds;
                    long written = FramesWritten;
                    if (written != lastWritten)
                    {
                        lastWritten = written;
                        lastProgress = now;
                    }

                    if (now - lastProgress > StuckSeconds || now > budget)
                    {
                        error = error ?? $"the video writer stopped with {PendingFrames} frames left";
                        ffmpeg.Kill();
                        writer.Join(5000);
                        return;
                    }

                    if (now > 1.0)
                    {
                        showing = true;
                        float done = pendingAtStart > 0 ? 1f - Mathf.Clamp01(PendingFrames / (float)pendingAtStart) : 1f;
                        EditorUtility.DisplayProgressBar("N-GON Recorder", $"Writing the video: {PendingFrames} frames left", done);
                    }
                }
            }
            finally
            {
                if (showing)
                {
                    EditorUtility.ClearProgressBar();
                }
            }
        }

        // Frames written per second since the first write.
        private double WriteRate()
        {
            long start = Interlocked.Read(ref firstWriteTicks);
            if (start == 0)
            {
                return 0;
            }

            double seconds = (Stopwatch.GetTimestamp() - start) / (double)Stopwatch.Frequency;
            return seconds > 0.1 ? FramesWritten / seconds : 0;
        }

        /// <summary>Stops at once after a failure: ffmpeg is killed and nothing more is written.</summary>
        internal void Abort()
        {
            if (!finished)
            {
                finished = true;
                lock (writeQueue)
                {
                    finishing = true;
                    error = error ?? "aborted";
                    Monitor.PulseAll(writeQueue);
                }
            }

            ffmpeg.Kill();
            writer.Join(5000);
        }

        public void Dispose()
        {
            if (!finished)
            {
                Abort();
            }

            ffmpeg.Dispose();
            ReleaseGpu();
            lock (pool)
            {
                pool.Clear();
            }
        }

        private void ReleaseGpu()
        {
            if (target != null)
            {
                target.Release();
                UnityEngine.Object.DestroyImmediate(target);
            }

            if (material != null)
            {
                UnityEngine.Object.DestroyImmediate(material);
            }
        }
    }
}