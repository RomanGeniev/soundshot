using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace GraphiteCompanion.Audio
{
    /// <summary>Timestamped 48 kHz stereo PCM. A short delivery reserve does not shift media time.</summary>
    public sealed class RecordingAudio : IDisposable
    {
        private sealed class Output
        {
            public readonly Stream Stream;
            private readonly System.Collections.Concurrent.BlockingCollection<byte[]> queue;
            private readonly bool replay;
            private int pendingBytes;
            public volatile bool Dead;

            public Output(Stream s, bool replay)
            {
                Stream = s;
                this.replay = replay;
                // The pump can post every 5 ms. 600 packets can be just 3 s.
                // Allow the replay's 15 s first-frame deadline plus one timer tick.
                queue = new(boundedCapacity: replay ? 4096 : 600);
                new Thread(Run) { IsBackground = true, Name = "RecordingAudio.Out", Priority = ThreadPriority.AboveNormal }.Start();
            }

            public void Post(byte[] data)
            {
                if (Dead || queue.IsAddingCompleted) return;
                const int maxReplayBytes = 16 * RecordingClock.Rate * 4; // stereo s16le, ~3 MiB
                if ((replay && Interlocked.Add(ref pendingBytes, data.Length) > maxReplayBytes) || !queue.TryAdd(data))
                {
                    // Do not silently abandon an OPEN PCM pipe: FFmpeg then waits
                    // forever for audio while retaining video frames in memory.
                    Dead = true;
                    Close();
                    ThreadPool.QueueUserWorkItem(_ => { try { Stream.Dispose(); } catch { } });
                }
            }

            public void Close() { try { queue.CompleteAdding(); } catch { } }

            private void Run()
            {
                try
                {
                    foreach (var d in queue.GetConsumingEnumerable())
                    {
                        Stream.Write(d, 0, d.Length);
                        Stream.Flush();
                        if (replay) Interlocked.Add(ref pendingBytes, -d.Length);
                    }
                }
                catch { Dead = true; } // ffmpeg exited
                finally { try { Stream.Dispose(); } catch { } }
            }
        }

        private readonly RecordingClock clock = new();
        private readonly List<RecordingTimeline> sources = new();
        private readonly List<IDisposable> captures = new();
        private readonly List<Output> outputs = new();
        private readonly Thread pump;
        private Thread? recovery;
        private readonly ManualResetEventSlim stop = new(false);
        private volatile RecordingTimeline[]? liveSources;
        private volatile string? warning;
        public string? Warning => warning;

        // A missing endpoint must not tear down the video ring or the other input.
        // Re-open only the selected source. The mixer keeps its original QPC epoch.
        private sealed class Endpoint(bool loopback, string? id)
        {
            private TimestampedAudioCapture? capture;
            private string? opened;
            private volatile bool lost;
            private long nextProbeLog;
            private bool confirmingRecovery;
            public bool Offline => lost || confirmingRecovery || Timeline == null;
            public RecordingTimeline? Timeline { get; private set; }
            public string Name => loopback ? "звук ПК" : "микрофон";
            public void Refresh(RecordingClock clock)
            {
                MMDevice? device = null;
                bool creatingEnumerator = true;
                try
                {
                    using var en = new MMDeviceEnumerator();
                    creatingEnumerator = false;
                    device = !loopback && !string.IsNullOrEmpty(id) ? en.GetDevice(id) :
                        en.GetDefaultAudioEndpoint(loopback ? DataFlow.Render : DataFlow.Capture,
                            loopback ? Role.Multimedia : Role.Communications);
                    if (device.State != DeviceState.Active) throw new IOException("Устройство отключено");
                    if (!lost && capture != null && opened == device.ID)
                    {
                        confirmingRecovery = false;
                        return;
                    }
                    Close();
                    // A capture thread can fail just after Start. Keep a prior
                    // outage visible until a subsequent poll confirms recovery.
                    confirmingRecovery = lost || confirmingRecovery;
                    lost = false;
                    opened = device.ID;
                    capture = new TimestampedAudioCapture(device, loopback, format =>
                    {
                        Timeline = new RecordingTimeline(format, clock);
                        return Timeline.Write;
                    }, _ => lost = true);
                    device = null;
                }
                // Windows can briefly fail COM activation while the existing WASAPI
                // stream still delivers packets. A failed discovery probe must not
                // dispose that stream or discard its timeline before the next poll.
                catch (Exception ex) when (capture != null && !lost &&
                    ((device == null && ex is InvalidCastException) ||
                     (creatingEnumerator && ex is System.Runtime.InteropServices.COMException)))
                {
                    long now = Environment.TickCount64;
                    if (now >= nextProbeLog)
                    {
                        nextProbeLog = now + 60_000;
                        GraphiteCompanion.Services.SettingsStore.LogError(
                            new IOException($"Не удалось обновить список устройств ({Name}). Текущий поток сохранён.", ex));
                    }
                }
                catch (Exception ex)
                {
                    Close();
                    if (!lost) GraphiteCompanion.Services.SettingsStore.LogError(ex);
                    lost = true;
                }
                finally { device?.Dispose(); }
            }
            public void Close()
            {
                capture?.Dispose();
                capture = null;
                Timeline = null;
            }
        }

        private void MaintainInputs(List<Endpoint> endpoints)
        {
            try
            {
                while (running)
                {
                    foreach (var endpoint in endpoints) if (running) endpoint.Refresh(clock);
                    var live = new List<RecordingTimeline>();
                    var offline = new List<string>();
                    foreach (var endpoint in endpoints)
                    {
                        if (endpoint.Timeline is { } source) live.Add(source);
                        if (endpoint.Offline) offline.Add(endpoint.Name);
                    }
                    liveSources = live.ToArray();
                    warning = offline.Count == 0 ? null : "Нет сигнала · " + string.Join(", ", offline);
                    if (stop.Wait(3000)) break;
                }
            }
            catch (Exception ex) { if (running) Fail(ex); }
            finally { foreach (var endpoint in endpoints) endpoint.Close(); }
        }
        private volatile bool running = true, failed;
        public bool Failed => failed;
        internal RecordingClock Clock => clock;

        internal RecordingAudio(RecordingClock clock, IEnumerable<RecordingTimeline> timelines)
        {
            this.clock = clock; sources.AddRange(timelines);
            pump = NewPump(); pump.Start();
        }

        // Kept for device-free regression tests. Production captures preserve native QPC timestamps.
        public RecordingAudio(IEnumerable<IWaveIn> input)
        {
            try
            {
                foreach (var capture in input)
                {
                    var timeline = new RecordingTimeline(capture.WaveFormat, clock); sources.Add(timeline);
                    capture.DataAvailable += (_, e) => timeline.Write(e.Buffer, e.BytesRecorded,
                        RecordingClock.Qpc100ns - (long)(e.BytesRecorded / (double)capture.WaveFormat.AverageBytesPerSecond * 10_000_000));
                    capture.RecordingStopped += (_, e) => { if (e.Exception != null) Fail(e.Exception); };
                    captures.Add(capture); capture.StartRecording();
                }
                pump = NewPump(); pump.Start();
            }
            catch { foreach (var capture in captures) capture.Dispose(); throw; }
        }

        public RecordingAudio(bool systemSound, bool microphone, string? microphoneDeviceId = null, bool resilient = false)
        {
            if (resilient)
            {
                var endpoints = new List<Endpoint>();
                if (systemSound) endpoints.Add(new Endpoint(true, null));
                if (microphone) endpoints.Add(new Endpoint(false, microphoneDeviceId));
                liveSources = [];
                recovery = new Thread(() => MaintainInputs(endpoints)) { IsBackground = true, Name = "RecordingAudio.Inputs" };
                recovery.Start();
                pump = NewPump(); pump.Start();
                return;
            }
            try
            {
                using var en = new MMDeviceEnumerator();
                if (systemSound) AddCapture(() => en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia), true,
                    "Не удалось открыть системный звук для записи. Проверьте устройство вывода Windows.");
                if (microphone) AddCapture(() => string.IsNullOrEmpty(microphoneDeviceId)
                        ? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications) : en.GetDevice(microphoneDeviceId), false,
                    "Не удалось открыть выбранный микрофон для записи. Подключите его или выберите другой в разделе записи экрана.");
                pump = NewPump(); pump.Start();
            }
            catch { foreach (var capture in captures) capture.Dispose(); throw; }
        }
        private void AddCapture(Func<MMDevice> getDevice, bool loopback, string error)
        {
            MMDevice? device = null;
            try
            {
                device = getDevice();
                if (device.State != DeviceState.Active) throw new InvalidOperationException("Устройство отключено");
                var capture = new TimestampedAudioCapture(device, loopback, format =>
                {
                    var timeline = new RecordingTimeline(format, clock); sources.Add(timeline); return timeline.Write;
                }, Fail);
                captures.Add(capture); device = null;
            }
            catch (Exception ex) { device?.Dispose(); throw new IOException(error, ex); }
        }
        private void Fail(Exception ex) { failed = true; GraphiteCompanion.Services.SettingsStore.LogError(ex); }
        private Thread NewPump() => new(Pump) { IsBackground = true, Name = "RecordingAudio", Priority = ThreadPriority.AboveNormal };
        public void AddOutput(Stream stream) { lock (outputs) outputs.Add(new Output(stream, recovery != null)); }
        public void RemoveOutput(Stream stream)
        {
            lock (outputs)
            {
                foreach (var o in outputs.FindAll(o => o.Stream == stream)) o.Close();
                outputs.RemoveAll(o => o.Stream == stream);
            }
        }
        private void Pump()
        {
            long written = 0;
            float gain = 1;
            var fixedSources = sources.ToArray();
            var buffer = new byte[RecordingClock.Rate / 10 * 4];
            while (running)
            {
                Thread.Sleep(5);
                lock (outputs) { if (outputs.Count == 0) continue; }
                long due = Math.Min(clock.ReadySamples - written, RecordingClock.Rate / 10);
                if (due <= 0) continue;
                var inputs = liveSources ?? fixedSources;
                for (int i = 0; i < due; i++)
                {
                    float left = 0, right = 0;
                    foreach (var source in inputs) { var value = source.Read(written + i); left += value.l; right += value.r; }
                    // Stereo-linked peak limiter with immediate attack and a smooth 100 ms release.
                    float peak = Math.Max(Math.Abs(left), Math.Abs(right));
                    float ceiling = peak > .97f ? .97f / peak : 1f;
                    gain = Math.Min(ceiling, gain + (1f - gain) / 4800f);
                    short l = (short)(left * gain * 32767), r = (short)(right * gain * 32767);
                    buffer[i * 4] = (byte)l; buffer[i * 4 + 1] = (byte)(l >> 8);
                    buffer[i * 4 + 2] = (byte)r; buffer[i * 4 + 3] = (byte)(r >> 8);
                }
                written += due;
                var chunk = buffer.AsSpan(0, (int)due * 4).ToArray();
                lock (outputs)
                {
                    foreach (var output in outputs) output.Post(chunk);
                    if (outputs.Exists(output => output.Dead)) failed = true;
                    foreach (var output in outputs.FindAll(output => output.Dead)) output.Close();
                    outputs.RemoveAll(output => output.Dead);
                }
            }
        }
        public void Dispose()
        {
            running = false; stop.Set(); pump.Join();
            if (recovery == null || recovery.Join(250)) stop.Dispose();
            lock (outputs) { foreach (var output in outputs) output.Close(); outputs.Clear(); }
            foreach (var capture in captures) capture.Dispose();
        }
    }
}
