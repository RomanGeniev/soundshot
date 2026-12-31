using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GraphiteCompanion.Audio;

namespace GraphiteCompanion.Services
{
    public sealed record RecordOptions
    {
        public IntPtr Monitor;            // HMONITOR to capture
        internal int CaptureAdapter, CaptureOutput;
        internal bool GraphicsCapture;
        public Rectangle MonitorBounds;
        public int RequestedHeight;       // 0 = native
        public int Height => RequestedHeight < MonitorBounds.Height ? RequestedHeight : 0;
        public int Width => Height == 0 ? 0 : (int)Math.Round(Height * (double)MonitorBounds.Width / MonitorBounds.Height / 2) * 2;
        public int Fps = 60;
        public int Quality = 1;           // 0 low, 1 medium, 2 high
        public bool SystemSound = true;
        public bool Microphone;
        public string? MicrophoneDeviceId;
        public bool HasAudio => SystemSound || Microphone;
        public int ReplaySeconds = 60;
        public string Folder = "";
    }

    /// <summary>
    /// Screen recording through FFmpeg with the GPU's own encoder (NVENC / AMF / Quick Sync, x264 as last resort).
    /// Replay buffer: FFmpeg keeps writing short segments into a ring in %LOCALAPPDATA%; saving copies the last
    /// N seconds and joins them into one mp4 without re-encoding. Manual recording: a second FFmpeg writes a
    /// fragmented mp4 straight into the target folder (safe even if the PC crashes), finalised on stop.
    /// </summary>
    public sealed partial class ReplayService : IDisposable, IAsyncDisposable
    {
        public enum Encoder { None, Nvenc, Amf, Qsv, X264 }

        private const int SegmentSeconds = 1;
        private readonly string RingDir;
        private readonly string logSuffix;
        private static Encoder detected;
        private static readonly SemaphoreSlim folderOrganizationGate = new(1, 1);

        /// <summary>One service records one monitor; <paramref name="id"/> keeps the ring buffers of several monitors apart.</summary>
        public ReplayService(string id)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) id = id.Replace(c, '_');
            RingDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                   "GraphiteCompanion", "replay-buffer", id);
            logSuffix = id;
        }

        /// <summary>Top folder of this monitor inside the recordings folder, e.g. "Монитор 2".</summary>
        public string MonitorName { get; set; } = "Монитор 1";

        private readonly JobObject job = new();
        private RecordingAudio? bufferAudio, recordAudio;
        private Process? bufferProc, recordProc;
        private CaptureProgress? bufferProgress, recordProgress;
        private ReplayRing? activeRing;
        private readonly List<ReplayRing> history = new();
        private bool ringInitialized;
        private string? recordTemp, recordRoot;
        private DateTime recordStarted;
        private bool recordHasAudio, disposalStarted;
        private Task? recordStopTask;
        private long cachedBufferBytes, bufferSizeCheckedAt;
        internal int BufferedSeconds => AvailableSeconds();
        internal ReplayRecovery Recovery { get; } = new();
        internal string? AudioWarning => bufferAudio?.Warning;
        internal bool BufferMatches(RecordOptions options) => BufferRunning && activeRing != null &&
            (activeRing.Options with { CaptureAdapter = 0, CaptureOutput = 0, GraphicsCapture = false, Folder = options.Folder }) == options;
        internal void SetReplayFolder(string folder)
        {
            if (activeRing != null) activeRing.Options.Folder = folder;
            foreach (var ring in history) ring.Options.Folder = folder;
        }
        internal bool RecordingStopping => recordStopTask is { IsCompleted: false };
        public DateTime RecordingSince { get; private set; }

        public Encoder Codec => detected;
        public static Encoder Detected => detected;
        public bool BufferRunning => bufferProc is { HasExited: false };
        public bool Recording => recordProc is { HasExited: false };
        internal bool HasBufferSession => bufferProc != null || BufferStopping;
        internal bool BufferStopping => bufferStop != null;
        internal bool OwnsBufferMonitor(IntPtr handle) =>
            (closingRing ?? activeRing)?.Options.Monitor == handle;
        internal bool HasRecordingSession => recordProc != null;
        internal bool CanSaveReplay => history.Count != 0 || (activeRing != null && RingReady(activeRing));
        internal bool BufferReceivingFrames => BufferRunning && bufferProgress?.ReceivingFrames(Environment.TickCount64) == true;
        internal bool BufferMatches(IntPtr monitor, Size size) =>
            activeRing?.Options is { } options && options.Monitor == monitor && options.MonitorBounds.Size == size;
        public string? LastError { get; private set; }

        internal sealed class CaptureProgress(long started)
        {
            private long frames;
            private long firstFrame;
            private long lastFrame = started;
            private volatile ReplayRecovery.Fault fault;
            private TaskCompletionSource? errorsDone;
            internal ReplayRecovery.Fault Fault => fault;
            internal bool Stable => HasFrames && Interlocked.Read(ref lastFrame) - Interlocked.Read(ref firstFrame) >= 90_000
                && DurationSeconds >= 90;

            internal void BeginErrors() => errorsDone = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal void ObserveError(string? line)
            {
                if (line == null) { errorsDone?.TrySetResult(); return; }
                // The following lines often say only "Generic error in an external library".
                if (fault == ReplayRecovery.Fault.Unknown) fault = ReplayRecovery.Classify(line);
            }
            internal void DrainErrors() => errorsDone?.Task.Wait(250);

            private long mediaTimeUs;
            public int DurationSeconds => (int)Math.Max(0, Interlocked.Read(ref mediaTimeUs) / 1_000_000);

            internal long Frames => Interlocked.Read(ref frames);
            internal long IdleMs(long now) => Math.Max(0, now - Interlocked.Read(ref lastFrame));
            public bool HasFrames => Frames > 0;
            public bool ReceivingFrames(long now) => HasFrames && now - Interlocked.Read(ref lastFrame) < 5000;

            public void Observe(string? line, long now)
            {
                if (line != null && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                    long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out long timestamp))
                    Interlocked.Exchange(ref mediaTimeUs, timestamp);
                if (line == null || !line.StartsWith("frame=", StringComparison.Ordinal) ||
                    !long.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out long count) ||
                    count <= frames) return;
                if (!HasFrames) Interlocked.Exchange(ref firstFrame, now);
                Interlocked.Exchange(ref lastFrame, now);
                Interlocked.Exchange(ref frames, count);
            }

            public bool Stalled(long now, bool interacting)
            {
                // Desktop Duplication repeats static frames. Foreground focus and mouse
                // input have no bearing on whether this capture is healthy.
                return IdleMs(now) >= (HasFrames ? 6000 : 15000);
            }
        }

        internal sealed class ReplayRing(string directory, RecordOptions options)
        {
            public readonly string Directory = directory;
            public readonly RecordOptions Options = options;
            public List<Segment>? Archived;
            public double Duration;
            public long LastPoll;
            public bool Ready;
            public bool AudioInterrupted;
            public readonly Queue<(int Time, string Title)> Titles = new();
            public bool DeletePending;
            public int Readers;
            public bool Incomplete;
        }

        internal string? RecoveryReason(long now, IntPtr? monitor, Size size)
        {
            if (bufferProc == null) return null;
            if (monitor == null) return "экран отключён";
            if (!BufferMatches(monitor.Value, size)) return "изменился экран или его разрешение";
            if (!BufferRunning) return "FFmpeg уже завершился";
            if (bufferAudio?.Failed == true) return "прервалась передача звука в FFmpeg";
            if (bufferProgress?.Stalled(now, false) != true) return null;
            return bufferProgress.HasFrames ? "перестали поступать кадры" : "нет первого кадра";
        }

        internal bool RecordingStalled(long now, bool interacting) => recordAudio?.Failed == true || recordProgress?.Stalled(now, interacting) == true;

        public static string EncoderName(Encoder e) => e switch
        {
            Encoder.Nvenc => "NVIDIA NVENC",
            Encoder.Amf => "AMD AMF",
            Encoder.Qsv => "Intel Quick Sync",
            Encoder.X264 => "процессор (x264)",
            _ => "—",
        };

        /// <summary>Picks the first hardware encoder that actually works on this PC.</summary>
        public static async Task<Encoder> DetectEncoderAsync()
        {
            if (detected != Encoder.None) return detected;
            foreach (var (enc, name) in new[] { (Encoder.Nvenc, "h264_nvenc"), (Encoder.Amf, "h264_amf"), (Encoder.Qsv, "h264_qsv") })
            {
                if (await FfmpegInstaller.RunAsync($"-f lavfi -i color=c=black:s=640x360:r=30 -frames:v 5 -c:v {name} -f null -") == 0)
                    return detected = enc;
            }
            return detected = Encoder.X264;
        }

        // ---------------- ffmpeg command ----------------

        [DllImport("dxgi.dll", ExactSpelling = true)]
        private static extern int CreateDXGIFactory(ref Guid iid, out IntPtr factory);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int EnumerateDxgi(IntPtr self, uint index, out IntPtr item);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int DescribeOutput(IntPtr self, out OutputDescription description);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OutputDescription
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
            public int Left, Top, Right, Bottom;
            public int Attached, Rotation;
            public IntPtr Monitor;
        }
        private static T DxgiMethod<T>(IntPtr instance, int slot) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

        private static RecordOptions BindCapture(RecordOptions options)
        {
            // Windows DISPLAY numbers are not DXGI output indices. Match HMONITOR,
            // including monitors attached to another graphics adapter.
            Guid iid = new("7b7166ec-21c7-44ae-b21a-c9ae321ae369");
            Marshal.ThrowExceptionForHR(CreateDXGIFactory(ref iid, out IntPtr factory));
            try
            {
                var adapters = DxgiMethod<EnumerateDxgi>(factory, 7);
                for (uint a = 0; ; a++)
                {
                    int hr = adapters(factory, a, out IntPtr adapter);
                    if (hr == unchecked((int)0x887A0002)) break;
                    Marshal.ThrowExceptionForHR(hr);
                    try
                    {
                        var outputs = DxgiMethod<EnumerateDxgi>(adapter, 7);
                        for (uint o = 0; ; o++)
                        {
                            hr = outputs(adapter, o, out IntPtr output);
                            if (hr == unchecked((int)0x887A0002)) break;
                            Marshal.ThrowExceptionForHR(hr);
                            try
                            {
                                Marshal.ThrowExceptionForHR(DxgiMethod<DescribeOutput>(output, 7)(output, out var desc));
                                if (desc.Attached != 0 && desc.Monitor == options.Monitor)
                                    return options with { CaptureAdapter = (int)a, CaptureOutput = (int)o };
                            }
                            finally { Marshal.Release(output); }
                        }
                    }
                    finally { Marshal.Release(adapter); }
                }
            }
            finally { Marshal.Release(factory); }
            throw new IOException("Выбранный монитор сейчас недоступен для записи");
        }

        private string VideoInput(RecordOptions o)
        {
            var sb = new StringBuilder(o.GraphicsCapture
                ? $"gfxcapture=hmonitor={(ulong)o.Monitor}:max_framerate={o.Fps}:capture_cursor=1:resize_mode=scale_aspect:width={(o.Width > 0 ? o.Width : o.MonitorBounds.Width)}:height={(o.Height > 0 ? o.Height : o.MonitorBounds.Height)}"
                : $"ddagrab=output_idx={o.CaptureOutput}:framerate={o.Fps}:draw_mouse=1:dup_frames=1");
            if (!o.GraphicsCapture && o.Width > 0) sb.Append($",scale_d3d11=width={o.Width}:height={o.Height}");
            // GPU frames go straight into NVENC / AMF; Quick Sync and x264 need them in normal memory
            if (Codec is Encoder.Qsv or Encoder.X264) sb.Append(",hwdownload,format=bgra");
            return sb.ToString();
        }

        private string Encode(RecordOptions o)
        {
            int[] cq = { 28, 23, 19 };            // low / medium / high
            int q = cq[Math.Clamp(o.Quality, 0, 2)];
            string keys = $"-g {o.Fps} -force_key_frames expr:gte(t,n_forced*{SegmentSeconds})";
            string v = Codec switch
            {
                Encoder.Nvenc => $"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -cq {q} -b:v 0",
                Encoder.Amf => $"-c:v h264_amf -quality balanced -rc cqp -qp_i {q} -qp_p {q + 2}",
                Encoder.Qsv => $"-c:v h264_qsv -preset veryfast -global_quality {q}",
                _ => $"-c:v libx264 -preset veryfast -crf {q + 2} -pix_fmt yuv420p",
            };
            // The default shortest queue can retain TEN SECONDS of uncompressed GPU
            // frames (tens of GB at 4K). Bound it to a small synchronization window.
            string a = o.HasAudio ? "-map 0:a -c:a aac -b:a 160k -shortest -shortest_buf_duration 0.1" : "";
            return $"-map 0:v {v} {keys} -fps_mode vfr {a}";
        }

        private string Inputs(RecordOptions o, RecordingAudio? sessionAudio = null) =>
            $"-init_hw_device d3d11va=capture:{o.CaptureAdapter} -filter_hw_device capture " +
            $"-filter_complex \"{VideoInput(o)},{sessionAudio?.Clock.VideoTimestampFilter ?? "setpts=PTS-STARTPTS"}[v]\" " +
            (o.HasAudio ? "-thread_queue_size 64 -probesize 32 -analyzeduration 0 -f s16le -ar 48000 -ac 2 -i pipe:0 " : "");

        private Process Launch(string args, RecordingAudio? sessionAudio, string logName, CaptureProgress progress)
        {
            var psi = new ProcessStartInfo(FfmpegInstaller.ExePath,
                "-hide_banner -loglevel error -filter_buffered_frames 32 -nostats -stats_period 1 -progress pipe:1 -y " + args)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
            };
            var p = Process.Start(psi)!;
            try
            {
            job.Add(p); // ffmpeg dies together with SoundShot, even on a crash
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            string log = Path.Combine(SettingsStore.Folder, logName);
            progress.BeginErrors();
            p.ErrorDataReceived += (_, e) =>
            {
                progress.ObserveError(e.Data);
                if (e.Data == null) return;
                LastError = e.Data;
                try { File.AppendAllText(log, e.Data + "\n"); } catch { }
            };
            p.BeginErrorReadLine();
            p.OutputDataReceived += (_, e) => progress.Observe(e.Data, Environment.TickCount64);
            p.BeginOutputReadLine();
            sessionAudio?.AddOutput(p.StandardInput.BaseStream);
            return p;
            }
            catch
            {
                try { if (!p.HasExited) p.Kill(true); } catch { }
                p.Dispose();
                throw;
            }
        }

        private static RecordingAudio? CreateAudio(RecordOptions options) => options.HasAudio
            ? new RecordingAudio(options.SystemSound, options.Microphone, options.MicrophoneDeviceId) : null;

        // ---------------- replay buffer ----------------

        public void StartBuffer(RecordOptions o, bool preserve = false)
        {
            ObjectDisposedException.ThrowIf(disposalStarted, this);
            if (HasBufferSession) throw new InvalidOperationException("Предыдущий повтор ещё не завершён.");
            o = BindCapture(o);
            if (!preserve) ClearHistory();
            LastError = null;
            if (!ringInitialized)
            {
                Directory.CreateDirectory(RingDir);
                foreach (var f in Directory.EnumerateFiles(RingDir, "seg*.ts")) { try { File.Delete(f); } catch { } }
                foreach (var d in Directory.EnumerateDirectories(RingDir))
                    if (Guid.TryParseExact(Path.GetFileName(d), "N", out _)) DeleteRingDirectory(d);
                ringInitialized = true;
            }
            string directory = Path.Combine(RingDir, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            activeRing = new ReplayRing(directory, o);
            try
            {
            bufferAudio = o.HasAudio ? new RecordingAudio(o.SystemSound, o.Microphone, o.MicrophoneDeviceId, resilient: true) : null;
            // spare segments: saving copies the oldest ones while FFmpeg keeps writing, long replays need more room
            int wrap = o.ReplaySeconds / SegmentSeconds + Math.Max(30, o.ReplaySeconds / 10);
            // Timestamps run on continuously across the segments (no -reset_timestamps): a segment holds 46 or 47
            // AAC frames (0.98 / 1.003 s), so joining zero-based segments shifted the sound by ~20 ms every second -
            // clicks, gaps and drift in saved replays. Continuous MPEG-TS segments are simply glued byte by byte.
            string args = Inputs(o, bufferAudio) + Encode(o).Replace("-map 0:v", "-map [v]") +
                          $" -f segment -segment_time {SegmentSeconds} -segment_format mpegts -segment_wrap {wrap}" +
                          $" -segment_list_size {wrap - 1} -segment_list_type csv -segment_list \"{Path.Combine(directory, "segments.csv")}\"" +
                          $" -flush_packets 1 \"{Path.Combine(directory, "seg%04d.ts")}\"";
            bufferProgress = new CaptureProgress(Environment.TickCount64);
            bufferProc = Launch(args, bufferAudio, $"replay-{logSuffix}.log", bufferProgress);
            QueueReplayLog($"запуск PID={bufferProc.Id} метод={(o.GraphicsCapture ? "gfxcapture" : "ddagrab")} кодировщик={Codec}");
            }
            catch
            {
                DropAudio(ref bufferAudio);
                ReleaseRing(activeRing); activeRing = null; bufferProgress = null;
                throw;
            }
        }

        // Dispatcher-owned state. A worker owns the old process and audio until
        // exit. Never hand it a mutable live ring or a list used by a snapshot.
        private const int ReplayExitGraceMs = 3000;
        private Task<(Process? Pending, ReplayRing? Saved)>? bufferStop;
        private ReplayRing? closingRing;
        private (CaptureProgress Progress, bool Failed)? recoveryStop;
        private static readonly object replayLogLock = new();

        private void QueueReplayLog(string message)
        {
            var when = DateTimeOffset.Now;
            _ = Task.Run(() => LogReplay(when, message));
        }

        private void LogReplay(DateTimeOffset when, string message)
        {
            try
            {
                lock (replayLogLock)
                {
                    Directory.CreateDirectory(SettingsStore.Folder);
                    string file = Path.Combine(SettingsStore.Folder, "replay-events.log");
                    if (File.Exists(file) && new FileInfo(file).Length >= 512 * 1024)
                        File.Move(file, file + ".1", true);
                    File.AppendAllText(file, $"{when:O} [{logSuffix}] {message}{Environment.NewLine}");
                }
            }
            catch { } // An unwritable log must never prevent stopping the encoder.
        }

        internal void RecoverBuffer(string reason, bool sameDisplay)
        {
            // On a display change the last stderr line may still be in transit.
            // Retain this session until the worker has drained it.
            if (bufferProgress != null) recoveryStop = (bufferProgress, sameDisplay || !BufferRunning);
            StopBuffer(preserve: true, reason: reason);
        }

        internal void ReplayStartFailed() =>
            ScheduleRecovery(Recovery.UseGraphicsCapture, false, ReplayRecovery.Fault.Unknown);

        private void ScheduleRecovery(bool graphics, bool stable, ReplayRecovery.Fault fault)
        {
            int delay = Recovery.Failed(Environment.TickCount64, graphics, stable, fault);
            QueueReplayLog($"следующая_попытка_с={delay} метод={(Recovery.UseGraphicsCapture ? "gfxcapture" : "ddagrab")} признак={fault}");
        }

        public void StopBuffer(bool preserve = false, string reason = "повторы выключены")
        {
            if (bufferStop == null && bufferProc is { } proc)
            {
                var audio = bufferAudio;
                var progress = bufferProgress;
                closingRing = activeRing;
                bool withAudio = closingRing?.Options.HasAudio == true;
                bufferAudio = null;
                bufferProc = null;
                bufferProgress = null;
                long now = Environment.TickCount64;
                var when = DateTimeOffset.Now;
                string detail = $"остановка PID={proc.Id} причина={reason} кадров={progress?.Frames ?? 0} " +
                    $"без_кадров_мс={progress?.IdleMs(now) ?? 0} ввод={(withAudio ? "EOF" : "q")}";
                var snapshot = preserve && closingRing != null
                    ? new ReplayRing(closingRing.Directory, closingRing.Options) : null;
                bufferStop = Task.Run(() =>
                {
                    var pending = StopReplayProcess(proc, audio, withAudio, when, detail, progress);
                    return (pending, pending == null ? ReadFinalSegments(snapshot) : null);
                });
            }
            // While preserving, completed segments stay available to the picker.
            // A subsequent explicit disable wins even if recovery is in progress.
            if (!preserve)
            {
                recoveryStop = null;
                Recovery.Reset();
                if (bufferStop == null) ReleaseRing(activeRing);
                activeRing = null;
                ClearHistory();
                bufferSizeCheckedAt = 0;
            }
        }

        private Process? StopReplayProcess(Process proc, RecordingAudio? audio, bool withAudio,
                                           DateTimeOffset when, string detail, CaptureProgress? progress)
        {
            var timer = Stopwatch.StartNew();
            int pid = proc.Id;
            string result = "уже завершён";
            bool exited = false;
            try
            {
                try { audio?.RemoveOutput(proc.StandardInput.BaseStream); } catch { }
                if (!proc.HasExited)
                {
                    RequestProcessExit(proc, withAudio);
                    result = "штатный выход";
                }
                LogReplay(when, detail);
                // Wait on the process handle, not on completion of stderr callbacks.
                if (!proc.WaitForExit(ReplayExitGraceMs) && !proc.HasExited)
                {
                    result = "принудительная остановка после тайм-аута";
                    try { proc.Kill(true); }
                    catch (Exception ex) { result = "ошибка остановки " + ex.GetType().Name; }
                    proc.WaitForExit(1000);
                }
                exited = proc.HasExited;
                string code = exited ? proc.ExitCode.ToString(CultureInfo.InvariantCulture) : "выход не подтверждён";
                if (result == "штатный выход" && exited && proc.ExitCode != 0) result = "выход с ошибкой";
                if (exited) progress?.DrainErrors();
                LogReplay(DateTimeOffset.Now, $"PID={pid} {result} мс={timer.ElapsedMilliseconds} код={code} признак={progress?.Fault}");
            }
            catch (Exception ex)
            {
                LogReplay(DateTimeOffset.Now, $"PID={pid} ошибка ожидания {ex.GetType().Name} мс={timer.ElapsedMilliseconds}");
            }
            finally
            {
                DropAudio(ref audio);
                if (exited) proc.Dispose();
            }
            // Keep ownership even when Windows refused the fallback termination.
            return exited ? null : proc;
        }

        // Called from the existing one-second dispatcher tick, also on shutdown.
        // No delayed callback can restart a deselected screen or stale settings.
        internal void FinishBufferStop()
        {
            if (bufferStop is not { IsCompletedSuccessfully: true } finished) return;
            var (pending, saved) = finished.Result;
            if (pending != null)
            {
                if (!pending.HasExited && !disposalStarted) return;
                if (pending.HasExited) QueueReplayLog($"PID={pending.Id} подтверждён поздний выход код={pending.ExitCode}");
                pending.Dispose();
                if (activeRing != null && !disposalStarted)
                {
                    var snapshot = new ReplayRing(activeRing.Directory, activeRing.Options);
                    bufferStop = Task.Run(() => ((Process?)null, ReadFinalSegments(snapshot)));
                    return;
                }
            }
            bufferStop = null;
            var ring = closingRing;
            closingRing = null;
            if (recoveryStop is { } stop && ring != null && !disposalStarted &&
                (stop.Failed || stop.Progress.Fault != ReplayRecovery.Fault.Unknown))
                ScheduleRecovery(ring.Options.GraphicsCapture, stop.Progress.Stable, stop.Progress.Fault);
            recoveryStop = null;
            bufferSizeCheckedAt = 0;
            if (ring != null && activeRing == ring && saved != null)
            {
                ring.Archived = saved.Archived;
                ring.Duration = saved.Duration;
                ring.Incomplete |= saved.Incomplete;
                history.Add(ring);
            }
            else ReleaseRing(ring);
            activeRing = null;
        }

        private static void ReleaseRing(ReplayRing? ring)
        {
            if (ring == null) return;
            ring.DeletePending = true;
            if (ring.Readers == 0) DeleteRingDirectory(ring.Directory);
        }

        private static void DeleteRingDirectory(string directory)
        {
            try { Directory.Delete(directory, true); } catch { }
        }

        // ---------------- manual recording ----------------

        public void StartRecording(RecordOptions o, string title)
        {
            ObjectDisposedException.ThrowIf(disposalStarted, this);
            if (Recording || RecordingStopping) return;
            o = BindCapture(o);
            try
            {
            Directory.CreateDirectory(o.Folder);
            recordRoot = o.Folder;
            recordStarted = DateTime.Now;
            recordTemp = Path.ChangeExtension(UniquePath(o.Folder, "Запись", title, recordStarted), $"{Guid.NewGuid():N}.recording.mp4");
            recordAudio = CreateAudio(o);
            string args = Inputs(o, recordAudio) + Encode(o).Replace("-map 0:v", "-map [v]") +
                          $" -movflags +frag_keyframe+empty_moov+default_base_moof \"{recordTemp}\"";
            recordProgress = new CaptureProgress(Environment.TickCount64);
            recordHasAudio = o.HasAudio;
            recordProc = Launch(args, recordAudio, $"record-{logSuffix}.log", recordProgress);
            RecordingSince = DateTime.Now;
            }
            catch
            {
                DropAudio(ref recordAudio);
                recordRoot = recordTemp = null; recordProgress = null; recordHasAudio = false;
                throw;
            }
        }

        /// <summary>Stops and finalises the recording (fragmented → normal mp4); returns the file path.</summary>
        public async Task<string?> StopRecordingAsync(string game, bool interrupted = false)
        {
            if (recordProc == null) return null;
            var stoppedAudio = recordAudio;
            recordAudio = null;
            var process = DetachProcess(ref recordProc, stoppedAudio);
            string? temp = recordTemp, root = recordRoot;
            DateTime started = recordStarted;
            recordTemp = recordRoot = null;
            recordProgress = null;
            recordStopTask = StopProcessAsync(process, recordHasAudio, interrupted ? 250 : 1500);
            try { await recordStopTask; }
            finally { DropAudio(ref stoppedAudio); }
            if (temp == null || root == null || !File.Exists(temp)) return null;
            if (new FileInfo(temp).Length == 0) { File.Delete(temp); return null; }
            // the folder is chosen now: the game that was really played, not what happened to be in front at the start
            string target = UniquePath(root, "Запись", game, started);
            string pending = Path.Combine(Path.GetDirectoryName(target)!, $".recording-{Guid.NewGuid():N}.saving.mp4");
            try
            {
                int code = await FfmpegInstaller.RunAsync(
                    $"-y -i \"{temp}\" -map 0:v:0 -map 0:a:0? -c copy -abort_on empty_output -movflags +faststart \"{pending}\"",
                    600000, $"record-save-{logSuffix}.log");
                target = UniquePath(root, "Запись", game, started);
                if (code != 0 || !File.Exists(pending) || new FileInfo(pending).Length == 0)
                    throw new IOException($"Не удалось собрать запись. Исходный фрагмент сохранён: {temp}");
                target = CommitRecording(pending, root, "Запись", game, started);
                try { File.Delete(temp); } catch { }
                return target;
            }
            finally { try { File.Delete(pending); } catch { } }
        }

        // ---------------- helpers ----------------

        private string CommitRecording(string pending, string root, string kind, string game, DateTime when)
        {
            // Independent save tasks may finish in the same second. File.Move is the
            // atomic reservation; never overwrite an existing clip or lose the second save.
            while (true)
            {
                string target = UniquePath(root, kind, game, when);
                try { File.Move(pending, target); return target; }
                catch (IOException) when (File.Exists(target)) { }
            }
        }

        /// <summary>Layout: <root>/Монитор N/<программа>/<дата> — <тип>.<расширение>.</summary>
        private string UniquePath(string root, string kind, string game, DateTime when, string extension = ".mp4")
        {
            string folder = Path.Combine(root, SafeName(MonitorName), SafeName(game));
            Directory.CreateDirectory(folder);
            string file = $"{when.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture)} — {kind}";
            string path = Path.Combine(folder, file + extension);
            for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{file} ({i}){extension}");
            return path;
        }

        internal static async Task<int> OrganizeLegacyFoldersAsync(string root)
        {
            await folderOrganizationGate.WaitAsync();
            try { return await Task.Run(() => OrganizeLegacyFolders(root)); }
            finally { folderOrganizationGate.Release(); }
        }

        private static int OrganizeLegacyFolders(string root)
        {
            var parent = new DirectoryInfo(Path.GetFullPath(root));
            if (!parent.Exists) return 0;
            int moved = 0;
            foreach (var monitor in parent.EnumerateDirectories("Монитор *"))
            {
                if ((monitor.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    !int.TryParse(monitor.Name.AsSpan("Монитор ".Length), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
                    number <= 0) continue;
                foreach (string kind in new[] { "Видео", "Фото" })
                {
                    var legacy = new DirectoryInfo(Path.Combine(monitor.FullName, kind));
                    if (!legacy.Exists || (legacy.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (var game in legacy.EnumerateDirectories())
                    {
                        if ((game.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string destination = Path.Combine(monitor.FullName, game.Name);
                        Directory.CreateDirectory(destination);
                        if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0) continue;
                        foreach (var file in game.EnumerateFiles())
                        {
                            string extension = kind == "Видео" ? ".mp4" : ".png";
                            if (!file.Extension.Equals(extension, StringComparison.OrdinalIgnoreCase) ||
                                file.Name.StartsWith(".", StringComparison.Ordinal) ||
                                file.Name.EndsWith(".recording.mp4", StringComparison.OrdinalIgnoreCase) ||
                                file.Name.EndsWith(".saving.mp4", StringComparison.OrdinalIgnoreCase) ||
                                (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                            string target = Path.Combine(destination, file.Name);
                            for (int suffix = 2; ; suffix++)
                            {
                                try
                                {
                                    File.Move(file.FullName, target);
                                    moved++;
                                    break;
                                }
                                catch (IOException) when (File.Exists(target))
                                {
                                    target = Path.Combine(destination, $"{Path.GetFileNameWithoutExtension(file.Name)} ({suffix}){file.Extension}");
                                }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                                {
                                    SettingsStore.LogError(ex);
                                    break;
                                }
                            }
                        }
                        try { game.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                    }
                    try { legacy.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            return moved;
        }

        public static string SafeName(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, ' ');
            s = string.Join(" ", s.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim().TrimEnd('.');
            return s.Length == 0 ? "Запись экрана" : s.Length > 60 ? s[..60].Trim() : s;
        }

        /// <summary>Screenshot of one monitor as PNG in the game's folder (FFmpeg sees games that GDI shows black).</summary>
        public async Task<string> ScreenshotAsync(RecordOptions o, string game, System.Drawing.Rectangle bounds)
        {
            DateTime when = DateTime.Now;
            string target = UniquePath(o.Folder, "Скриншот", game, when, ".png");
            string pending = Path.Combine(Path.GetDirectoryName(target)!, ".shot-" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                bool captured = false;
                if (FfmpegInstaller.Installed)
                {
                    int code = await FfmpegInstaller.RunAsync(
                        $"-y -filter_complex \"gfxcapture=hmonitor={(ulong)o.Monitor}:max_framerate=5:capture_cursor=0,hwdownload,format=bgra[v]\" -map [v] -frames:v 1 \"{pending}\"", 2500);
                    captured = code == 0 && File.Exists(pending) && new FileInfo(pending).Length > 0;
                }
                if (!captured) await Task.Run(() =>
                {
                    using var bmp = new System.Drawing.Bitmap(bounds.Width, bounds.Height);
                    using (var g = System.Drawing.Graphics.FromImage(bmp)) g.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
                    bmp.Save(pending, System.Drawing.Imaging.ImageFormat.Png);
                });
                while (true)
                {
                    target = UniquePath(o.Folder, "Скриншот", game, when, ".png");
                    try { File.Move(pending, target); return target; }
                    catch (IOException) when (File.Exists(target)) { }
                }
            }
            finally { try { File.Delete(pending); } catch (IOException) { } }
        }

        private Process? DetachProcess(ref Process? p, RecordingAudio? sessionAudio)
        {
            var proc = p;
            p = null;
            if (proc == null) return null;
            try { sessionAudio?.RemoveOutput(proc.StandardInput.BaseStream); } catch { }
            return proc;
        }

        private static void RequestProcessExit(Process proc, bool withAudio)
        {
            // PCM owns stdin when audio is enabled. EOF plus -shortest finishes
            // both streams. Otherwise stdin accepts FFmpeg's quit command.
            // A blocked write or close must not prevent the timeout from firing.
            _ = Task.Run(() =>
            {
                try
                {
                    if (!withAudio) proc.StandardInput.WriteLine("q");
                    proc.StandardInput.Close();
                }
                catch { }
            });
        }

        private static async Task StopProcessAsync(Process? proc, bool withAudio, int graceMs)
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                {
                    RequestProcessExit(proc, withAudio);
                    var exited = proc.WaitForExitAsync();
                    if (await Task.WhenAny(exited, Task.Delay(graceMs)).ConfigureAwait(false) != exited)
                        proc.Kill(true);
                    await exited.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                }
            }
            catch { }
            finally { proc.Dispose(); }
        }

        private static void DropAudio(ref RecordingAudio? audio)
        {
            var previous = audio;
            audio = null;
            try { previous?.Dispose(); }
            catch (Exception ex) { SettingsStore.LogError(ex); }
        }

        /// <summary>Disk space the ring currently uses.</summary>
        public long BufferBytes()
        {
            long now = Environment.TickCount64;
            if (bufferSizeCheckedAt != 0 && now - bufferSizeCheckedAt < 3000) return cachedBufferBytes;
            try
            {
                cachedBufferBytes = (activeRing == null ? 0 : new DirectoryInfo(activeRing.Directory).EnumerateFiles().Sum(f => f.Length)) +
                                    history.Sum(r => r.Archived!.Sum(segment => segment.File.Length));
                bufferSizeCheckedAt = now;
                return cachedBufferBytes;
            }
            catch { return 0; }
        }

        public void Dispose()
        {
            if (disposalStarted) return;
            disposalStarted = true;
            StopBuffer(reason: "закрытие приложения");
            StopProcessAsync(DetachProcess(ref recordProc, recordAudio), recordHasAudio, 1500).GetAwaiter().GetResult();
            bufferStop?.GetAwaiter().GetResult();
            DropAudio(ref recordAudio);
            job.Dispose();
            FinishBufferStop();
        }

        public async ValueTask DisposeAsync()
        {
            if (disposalStarted) return;
            disposalStarted = true;
            StopBuffer(reason: "закрытие приложения");
            var recording = DetachProcess(ref recordProc, recordAudio);
            await Task.WhenAll(bufferStop ?? Task.CompletedTask,
                StopProcessAsync(recording, recordHasAudio, 1500), recordStopTask ?? Task.CompletedTask);
            recordProgress = null;
            DropAudio(ref recordAudio);
            job.Dispose();
            FinishBufferStop();
        }
    }

    /// <summary>Windows job object: child processes are killed when SoundShot exits for any reason.</summary>
    internal sealed class JobObject : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr a, string? name);
        [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int cls, ref Extended info, int size);
        [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

        [StructLayout(LayoutKind.Sequential)]
        private struct Basic { public long a, b; public uint LimitFlags; public UIntPtr c, d; public uint e; public UIntPtr f; public uint g, h; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Io { public ulong a, b, c, d, e, f; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Extended { public Basic Basic; public Io Io; public UIntPtr p1, p2, p3, p4; }

        private IntPtr handle;

        public JobObject()
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            var info = new Extended { Basic = new Basic { LimitFlags = 0x2000 } }; // KILL_ON_JOB_CLOSE
            SetInformationJobObject(handle, 9, ref info, Marshal.SizeOf<Extended>());
        }

        public void Add(Process p) { try { AssignProcessToJobObject(handle, p.Handle); } catch { } }

        public void Dispose()
        {
            if (handle != IntPtr.Zero) CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }
}
