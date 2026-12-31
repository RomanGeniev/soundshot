using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GraphiteCompanion.Services;

public sealed partial class ReplayService
{
    internal sealed record Segment(FileInfo File, double Start, double End);
    internal sealed record Portion(ReplayRing Ring, List<Segment> Segments)
    {
        public double Duration => Segments.Sum(s => s.End - s.Start);
        public (int Width, int Height) Size => Ring.Options.Height > 0
            ? (Ring.Options.Width, Ring.Options.Height)
            : (Ring.Options.MonitorBounds.Width, Ring.Options.MonitorBounds.Height);
    }

    private static List<Segment> Timeline(ReplayRing ring)
    {
        if (ring.Archived != null) return ring.Archived;
        var result = new List<Segment>();
        string path = Path.Combine(ring.Directory, "segments.csv");
        if (File.Exists(path))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                int last = line.LastIndexOf(','), first = last > 0 ? line.LastIndexOf(',', last - 1) : -1;
                if (first < 0 || !double.TryParse(line.AsSpan(first + 1, last - first - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double start) ||
                    !double.TryParse(line.AsSpan(last + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double end) ||
                    !double.IsFinite(start) || !double.IsFinite(end) || end <= start) continue;
                string name = Path.GetFileName(line[..first].Trim('"'));
                if (!name.StartsWith("seg", StringComparison.Ordinal) || !name.EndsWith(".ts", StringComparison.Ordinal)) continue;
                result.Add(new(new FileInfo(Path.Combine(ring.Directory, name)), start, end));
            }
        }
        if (result.Count > 0) return result;
        // Interrupted list update. Never include a possibly open last segment.
        var files = new DirectoryInfo(ring.Directory).GetFiles("seg*.ts")
            .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name).ToList();
        return files.Take(Math.Max(0, files.Count - 1)).Where(f => f.Length > 0)
            .Select((f, i) => new Segment(f, i, i + 1)).ToList();
    }

    private static bool TransportStream(FileInfo file)
    {
        try
        {
            if (!file.Exists || file.Length < 3 * 188) return false;
            using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[377];
            stream.ReadExactly(header);
            return header[0] == 0x47 && header[188] == 0x47 && header[376] == 0x47;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    // FFmpeg writes the last CSV entry at shutdown. Read this detached index
    // on the stop worker, without mutating the ring held by existing snapshots.
    private static ReplayRing? ReadFinalSegments(ReplayRing? ring)
    {
        if (ring == null) return null;
        for (int delay = 40; ; delay *= 2)
        {
            try
            {
                var segments = Timeline(ring);
                // Do not count unrecorded time as usable history.
                if (segments.RemoveAll(s => !s.File.Exists || s.File.Length < 564) != 0)
                    ring.Incomplete = true;
                if (segments.Count == 0) return null;
                ring.Archived = segments;
                ring.Duration = segments.Sum(s => s.End - s.Start);
                return ring;
            }
            catch (IOException ex) when (delay <= 320 && (ex.HResult & 0xffff) is 32 or 33)
            {
                // A short Windows sharing/lock violation need not cost the entire replay.
                Thread.Sleep(delay);
            }
            catch (Exception ex) { SettingsStore.LogError(ex); return null; }
        }
    }

    private static bool RingReady(ReplayRing ring)
    {
        long now = Environment.TickCount64;
        if (ring.LastPoll != 0 && now - ring.LastPoll < 750) return ring.Ready;
        ring.LastPoll = now;
        try
        {
            var timeline = Timeline(ring);
            if (timeline.Count != 0)
            {
                ring.Ready = true;
                ring.Duration = timeline[^1].End - timeline[0].Start;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return ring.Ready;
    }

    private void ClearHistory()
    {
        foreach (var ring in history) ReleaseRing(ring);
        history.Clear();
    }

    private int Limit => activeRing?.Options.ReplaySeconds ?? history.LastOrDefault()?.Options.ReplaySeconds ?? 0;
    private int AvailableSeconds()
    {
        if (activeRing != null) RingReady(activeRing);
        return (int)Math.Min(Limit, (activeRing?.Duration ?? 0) + history.Sum(r => r.Duration) + .001);
    }

    // Only completed media replaces older media. A fresh encoder reporting frame 1
    // or an empty/failed restart cannot evict the previous game's five minutes.
    internal void PrunePreviousBuffer()
    {
        if (history.Count == 0) return;
        if (activeRing != null) RingReady(activeRing);
        double kept = activeRing?.Duration ?? 0;
        for (int i = history.Count - 1; i >= 0; --i)
        {
            if (kept + .001 >= Limit)
            {
                ReleaseRing(history[i]);
                history.RemoveAt(i);
                bufferSizeCheckedAt = 0;
            }
            else kept += history[i].Duration;
        }
    }

    internal void ObserveTitle(string? title)
    {
        if (activeRing is not { } ring || bufferProgress is not { HasFrames: true } progress) return;
        int time = progress.DurationSeconds;
        if (bufferAudio?.Warning != null) ring.AudioInterrupted = true;
        while (ring.Titles.TryPeek(out var old) && old.Time < time - Limit - 2) ring.Titles.Dequeue();
        if (!string.IsNullOrEmpty(title)) ring.Titles.Enqueue((time, title));
    }

    // Reserve all epochs before opening the monitor picker. Selection time must
    // not become part of the clip. Referenced directories survive resets and exit.
    internal sealed class ReplaySnapshot : IDisposable
    {
        private readonly ReplayService owner;
        private readonly List<Portion> portions;
        private readonly DateTime when = DateTime.Now;
        private readonly string folder;
        private bool disposed;
        private readonly CancellationTokenSource cancel = new();
        private readonly string work;
        internal Task Prepared { get; }
        private bool saving;
        internal string Title { get; }
        internal int Seconds { get; }
        internal bool LostMedia { get; set; }
        internal bool Interrupted => LostMedia || portions.Count > 1 || portions.Any(p => p.Ring.AudioInterrupted || p.Ring.Incomplete);
        internal ReplaySnapshot(ReplayService service, List<Portion> parts, string fallback)
        {
            owner = service;
            portions = parts;
            folder = parts[^1].Ring.Options.Folder;
            Seconds = (int)Math.Round(parts.Sum(p => p.Duration));
            Title = parts.SelectMany(p => p.Ring.Titles.Where(t => t.Time >= p.Segments[0].Start && t.Time <= p.Segments[^1].End + 1))
                .GroupBy(t => t.Title, StringComparer.OrdinalIgnoreCase).MaxBy(g => g.Count())?.Key ?? fallback;
            work = Directory.CreateTempSubdirectory("SoundShotReplay-").FullName;
            foreach (var part in parts) part.Ring.Readers++;
            // Pin the live part immediately, before the picker opens. Only this
            // epoch can wrap. The others have no writer and cost no extra space.
            Prepared = parts[^1].Ring.Archived != null ? Task.CompletedTask :
                FreezeAsync(parts[^1], Path.Combine(work, $"{parts.Count-1}.ts"), cancel.Token);
        }
        private static async Task FreezeAsync(Portion part, string path, CancellationToken token)
        {
            // Reserve the oldest bytes first. Yield before any bulk I/O.
            using var first = OpenSegment(part.Segments[0]);
            var buffer = new byte[65536];
            int count = first.Read(buffer);
            await Task.Run(() =>
            {
                using var dst = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
                dst.Write(buffer, 0, count);
                for (int i = 0; i < part.Segments.Count; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    var segment = part.Segments[i];
                    using var src = i == 0 ? first : OpenSegment(segment);
                    if (i == 0 && count == segment.File.Length) continue;
                    src.CopyTo(dst);
                    VerifySegment(segment.File, src);
                }
            }, token).ConfigureAwait(false);
        }
        internal async Task<string> SaveAsync()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (saving) throw new InvalidOperationException("Этот откат уже сохраняется.");
            saving = true;
            await Prepared;
            return await owner.ExportAsync(portions, folder, Title, when, work);
        }
        internal Task Cleanup { get; private set; } = Task.CompletedTask;
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            cancel.Cancel();
            if (Prepared.IsCompleted) Release();
            else Cleanup = ReleaseWhenReady();
        }
        private async Task ReleaseWhenReady()
        {
            try { await Prepared; } catch { }
            Release();
        }
        private void Release()
        {
            _ = Prepared.Exception;
            cancel.Dispose();
            try { Directory.Delete(work, true); } catch { }
            foreach (var part in portions)
                if (--part.Ring.Readers == 0 && part.Ring.DeletePending) DeleteRingDirectory(part.Ring.Directory);
        }
    }

    internal ReplaySnapshot Snapshot(string fallback)
    {
        var portions = new List<Portion>();
        double remaining = Limit;
        bool damaged = false;
        var rings = new List<ReplayRing>(history);
        if (activeRing != null) rings.Add(activeRing);
        for (int i = rings.Count - 1; i >= 0 && remaining > .001; --i)
        {
            var ring = rings[i];
            List<Segment> timeline;
            try { timeline = Timeline(ring); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { SettingsStore.LogError(ex); damaged = true; continue; }
            if (timeline.Count == 0) continue;
            // A failed encoder can leave a short, non-empty journal containing
            // invalid TS data. Do not lose an older game to a bad restart.
            bool inspect = timeline.Count <= 15;
            var usable = timeline.Where(s => s.File.Exists && s.File.Length >= 564 &&
                (!inspect && s != timeline[0] && s != timeline[^1] || TransportStream(s.File))).ToList();
            damaged |= usable.Count != timeline.Count;
            timeline = usable;
            if (timeline.Count == 0) continue;
            // Keep the entire first GOP. Output -ss with stream copy can drop
            // it even at zero when B frames give the leading keyframe a negative DTS.
            double needed = remaining;
            int first = timeline.Count;
            while (first > 0 && needed > .001)
            {
                var s = timeline[--first];
                needed -= s.End - s.Start;
            }
            var selected = timeline.GetRange(first, timeline.Count - first);
            if (selected.Count == 0) continue;
            foreach (var s in selected)
                if (!s.File.Exists || s.File.Length == 0)
                    throw new IOException("Сегмент повтора недоступен. Повторите сохранение.");
            var part = new Portion(ring, selected);
            portions.Insert(0, part);
            remaining -= part.Duration;
        }
        if (portions.Count == 0 && damaged) throw new IOException("Повреждены сегменты повтора. Дождитесь новых кадров.");
        if (portions.Count == 0) throw new InvalidOperationException("Буфер ещё пуст — подождите пару секунд");
        return new ReplaySnapshot(this, portions, fallback) { LostMedia = damaged };
    }

    public async Task<string> SaveReplayAsync(string title)
    {
        using var snapshot = Snapshot(title);
        return await snapshot.SaveAsync();
    }

    private static FileStream OpenSegment(Segment segment)
    {
        var stream = new FileStream(segment.File.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);
        try { VerifySegment(segment.File, stream); return stream; }
        catch { stream.Dispose(); throw; }
    }

    private static void VerifySegment(FileInfo file, FileStream src)
    {
        if (src.Length != file.Length || File.GetLastWriteTimeUtc(file.FullName) != file.LastWriteTimeUtc)
            throw new IOException("Буфер обновился во время чтения. Повторите сохранение.");
    }

    private static void CopyPortion(Portion part, string path)
    {
        using var dst = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20);
        foreach (var segment in part.Segments)
        {
            using var src = OpenSegment(segment);
            src.CopyTo(dst);
            VerifySegment(segment.File, src);
        }
    }

    private async Task<string> ExportAsync(List<Portion> parts, string folder, string title, DateTime when, string work)
    {
        string? pending = null;
        string log = $"replay-save-{logSuffix}.log";
        double length = parts.Sum(p => p.Duration);
        async Task Run(string args, string output)
        {
            int code = await FfmpegInstaller.RunAsync("-y -nostdin " + args +
                $" -abort_on empty_output -movflags +faststart \"{output}\"", Math.Max(120000, (int)(length * 3000)), log);
            if (code != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
                throw new IOException($"FFmpeg не смог собрать повтор. Подробности: {Path.Combine(SettingsStore.Folder, log)}");
        }
        try
        {
            string target = UniquePath(folder, "Повтор", title, when);
            pending = Path.Combine(Path.GetDirectoryName(target)!, $".replay-{Guid.NewGuid():N}.saving.mp4");
            string Source(int index) => Path.Combine(work, $"{index}.ts");
            // Only archived portions remain. The live part was frozen at the shortcut.
            await Task.Run(() =>
            {
                for (int i = parts.Count - 1; i >= 0; --i)
                    if (!File.Exists(Source(i))) CopyPortion(parts[i], Source(i));
            });
            var size = parts.GroupBy(p => p.Size).MaxBy(g => g.Sum(p => p.Duration))!.Key;
            bool audio = parts.Any(p => p.Ring.Options.HasAudio);
            var manifest = new StringBuilder("ffconcat version 1.0\n");
            for (int i = 0; i < parts.Count; ++i)
            {
                var part = parts[i];
                string file = $"{i}.mp4";
                string output = parts.Count == 1 ? pending : Path.Combine(work, file);
                string input = $"-analyzeduration 10000000 -probesize 67108864 -i \"{Source(i)}\"";
                string video = "-c:v copy";
                // Keep the dominant (normally game) video bit-for-bit. Fit only
                // differently sized epochs, without stretching 4:3 to 16:9.
                if (size != part.Size)
                    video = $"-vf scale={size.Width}:{size.Height}:force_original_aspect_ratio=decrease:force_divisible_by=2,pad={size.Width}:{size.Height}:(ow-iw)/2:(oh-ih)/2,setsar=1 -c:v libx264 -preset veryfast -crf 18 -pix_fmt yuv420p";
                string sound = audio ? "-map 0:a:0 -c:a copy" : "-an";
                if (audio && !part.Ring.Options.HasAudio)
                {
                    input += " -f lavfi -i anullsrc=channel_layout=stereo:sample_rate=48000";
                    sound = "-map 1:a -c:a aac -b:a 160k -shortest";
                }
                await Run($"{input} -map 0:v:0 {video} {sound} -video_track_timescale 90000", output);
                File.Delete(Source(i));
                manifest.AppendLine($"file '{file}'");
            }
            if (parts.Count > 1)
            {
                string list = Path.Combine(work, "list.ffconcat");
                await File.WriteAllTextAsync(list, manifest.ToString(), new UTF8Encoding(false));
                await Run($"-f concat -safe 1 -i \"{list}\" -map 0:v:0 -map 0:a:0? -c copy", pending);
            }
            return CommitRecording(pending, folder, "Повтор", title, when);
        }
        finally
        {
            if (pending != null) { try { File.Delete(pending); } catch { } }
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
