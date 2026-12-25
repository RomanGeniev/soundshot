using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GraphiteCompanion.Services;

public sealed class FrameAccumulator
{
    private readonly Queue<(DateTime At,string Chain,double Ms)> frames=new();
    public void Clear() => frames.Clear();
    public void Add(DateTime at,string chain,double ms)
    {
        if(!double.IsFinite(ms)||ms<=0||ms>60000)return;
        frames.Enqueue((at,chain,ms));Trim(at);
    }
    private void Trim(DateTime now){while(frames.Count>6000||frames.Count>0&&now-frames.Peek().At>TimeSpan.FromSeconds(10))frames.Dequeue();}
    public (double? Fps,double? Time,double? Low) Read(DateTime now)
    {
        Trim(now);
        if (frames.Count == 0) return (null, null, null);
        // ETW delivers displayed frames in batches. Measure a full second ending at
        // the latest observed display event, even between two batches.
        DateTime latest = DateTime.MinValue;
        foreach (var frame in frames)
            if (frame.At <= now && frame.At > latest) latest = frame.At;
        if (latest == DateTime.MinValue || now - latest >= TimeSpan.FromSeconds(2))
            return (null, null, null);
        DateTime start = latest.AddSeconds(-1);
        // A process may display several surfaces. Choose one active chain and never sum them.
        var recent = frames.Where(f => f.At > start && f.At <= latest)
            .GroupBy(f => f.Chain).OrderByDescending(g => g.Count()).FirstOrDefault();
        if (recent == null) return (null, null, null);

        // An interval following a long pause can begin well before the observation window.
        // Include only the fraction of that displayed frame which overlaps the window.
        // Otherwise a single multi-second frame can suppress an entire second at 165 FPS.
        double elapsed = 0, count = 0;
        foreach (var frame in recent)
        {
            double overlap = Math.Min(frame.Ms, (frame.At - start).TotalMilliseconds);
            elapsed += overlap;
            count += overlap / frame.Ms;
        }
        if (count <= 0 || elapsed <= 0) return (null, null, null);
        var all = frames.Where(f => f.Chain == recent.Key && f.At <= latest && f.At > latest.AddSeconds(-10))
            .Select(f => f.Ms).OrderByDescending(ms => ms).ToArray();
        return (1000 * count / elapsed, elapsed / count,
            all.Length >= 100 ? 1000 / all.Take((int)Math.Ceiling(all.Length * .01)).Average() : null);
    }
    internal static (int Duration,int Chain) Header(string[] cells) =>
        (Array.FindIndex(cells,s=>s.Equals("msBetweenPresents",StringComparison.OrdinalIgnoreCase)),
         Array.FindIndex(cells,s=>s.Equals("SwapChainAddress",StringComparison.OrdinalIgnoreCase)));

    public static string[] Csv(string text)
    {
        var result=new List<string>();var cell=new StringBuilder();bool quote=false;
        for(int i=0;i<text.Length;i++){char c=text[i];if(c=='"'){if(quote&&i+1<text.Length&&text[i+1]=='"'){cell.Append('"');i++;}else quote=!quote;}else if(c==','&&!quote){result.Add(cell.ToString());cell.Clear();}else cell.Append(c);}
        result.Add(cell.ToString());return result.ToArray();
    }
}
internal sealed class FrameMetrics : IDisposable
{
    private Process? process;
    private readonly object gate = new();
    private readonly FrameAccumulator application = new(), desktopFrames = new();
    private HashSet<int> family = new();
    private (int Pid, long Start) root;
    private int desktopPid;
    private string status = DisabledMessage;
    private string session = "";
    private DateTime nextAttempt;
    private volatile bool permissionDenied;
    private Task? reader, errorReader;
    internal const string WaitingMessage = "Ожидаем кадры выбранного приложения";
    internal const string ClosedMessage = "Выбранный процесс закрыт";
    internal const string DisabledMessage = "FPS выключен";
    internal const string AccessMessage = "FPS: нет доступа к трассировке Windows";
    internal static bool IsAccessError(string line) => line.Contains("access denied",StringComparison.OrdinalIgnoreCase)
        || line.Contains("access is denied",StringComparison.OrdinalIgnoreCase) || line.Contains("0x80070005",StringComparison.OrdinalIgnoreCase)
        || line.Contains("privilege not held",StringComparison.OrdinalIgnoreCase);
    public string Status { get { lock(gate) return status; } }

    private static DateTime EventTime(long qpc) => DateTime.UnixEpoch + TimeSpan.FromSeconds((double)qpc / Stopwatch.Frequency);

    internal sealed class DisplayColumns
    {
        private int pid=-1, chain=-1, dropped=-1, qpc=-1, latency=-1, interval=-1, last;
        public bool Ready => interval >= 0;
        public void ReadHeader(string[] cells)
        {
            int Column(string name) => Array.FindIndex(cells, s => s.Equals(name, StringComparison.OrdinalIgnoreCase));
            pid = Column("ProcessID"); chain = Column("SwapChainAddress"); dropped = Column("Dropped");
            qpc = Column("QPCTime"); latency = Column("msUntilDisplayed"); interval = Column("msBetweenDisplayChange");
            if (pid < 0 || chain < 0 || dropped < 0 || qpc < 0 || latency < 0) interval = -1;
            last = Math.Max(Math.Max(Math.Max(pid,chain),Math.Max(dropped,qpc)),Math.Max(latency,interval));
        }
        public bool TryGet(string[] cells, out int source, out string swap, out DateTime timestamp, out double duration)
        {
            source = 0; swap = ""; timestamp = default; duration = 0;
            if (!Ready || cells.Length <= last || cells[dropped] != "0"
                || !int.TryParse(cells[pid],out source) || !long.TryParse(cells[qpc],out var ticks) || ticks < 0
                || !double.TryParse(cells[latency], NumberStyles.Float,CultureInfo.InvariantCulture,out var delay)
                || !double.IsFinite(delay) || delay < 0 || delay > 60000
                || !double.TryParse(cells[interval],NumberStyles.Float,CultureInfo.InvariantCulture,out duration)
                || !double.IsFinite(duration) || duration <= 0 || duration > 60000) return false;
            timestamp = EventTime(ticks).AddMilliseconds(delay);
            swap = cells[chain];
            return true;
        }
    }

    internal static string Extract()
    {
        const string hash="364E5D98D4D134BD54DD25C22ED2CA2F4883F8BC3ED6502BEE0C151E3436D30C";
        string folder=Path.Combine(SettingsStore.Folder,"Monitoring","PresentMon-2.3.1");Directory.CreateDirectory(folder);
        string path=Path.Combine(folder,"PresentMon.exe");
        bool Valid(){try{using var f=File.OpenRead(path);return Convert.ToHexString(SHA256.HashData(f))==hash;}catch{return false;}}
        if(Valid())return path;
        string temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try{using(var input=Assembly.GetExecutingAssembly().GetManifestResourceStream("SoundShot.PresentMon")??throw new IOException("Компонент FPS отсутствует"))using(var output=File.Create(temp))input.CopyTo(output);
            using(var check=File.OpenRead(temp))if(Convert.ToHexString(SHA256.HashData(check))!=hash)throw new IOException("Повреждён компонент FPS");
            File.Move(temp,path,true);return path;
        }finally{if(File.Exists(temp))File.Delete(temp);}
    }
    public void Configure(bool enabled, FrameTarget.Target target, HashSet<int> sources, int dwm)
    {
        lock (gate)
        {
            if ((target.Pid, target.Start) != root || !family.SetEquals(sources))
                application.Clear();
            if (desktopPid != dwm) desktopFrames.Clear();
            root = (target.Pid, target.Start);
            family = sources;
            desktopPid = dwm;
        }
        if (!enabled)
        {
            Stop();
            lock (gate) { application.Clear(); desktopFrames.Clear(); status = DisabledMessage; }
            permissionDenied = false;
            nextAttempt = default;
            return;
        }
        if (process is {HasExited:false} || permissionDenied || DateTime.UtcNow < nextAttempt) return;
        nextAttempt = DateTime.UtcNow.AddSeconds(10);
        Stop();
        lock (gate) status = WaitingMessage;
        try
        {
            session = "SoundShotFrames-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
            var start = new ProcessStartInfo(Extract()) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true,
                RedirectStandardError=true, WindowStyle=ProcessWindowStyle.Hidden };
            foreach (var arg in new[]{"--output_stdout","--no_console_stats","--v1_metrics","--qpc_time","--exclude_dropped",
                "--no_track_input","--no_track_gpu","--session_name",session}) start.ArgumentList.Add(arg);
            var child = Process.Start(start) ?? throw new IOException("Не удалось запустить FPS");
            process = child;
            reader = Task.Run(async () =>
            {
                var columns = new DisplayColumns();
                try
                {
                    string? line;
                    while ((line = await child.StandardOutput.ReadLineAsync()) != null)
                    {
                        if (line.Length > 8192) continue;
                        var cells = FrameAccumulator.Csv(line);
                        if (!columns.Ready)
                        {
                            columns.ReadHeader(cells);
                            if (IsAccessError(line)) Report(child,line);
                            continue;
                        }
                        if (!columns.TryGet(cells,out int source,out string swap,out var at,out var duration)) continue;
                        lock (gate)
                        {
                            if (!ReferenceEquals(process,child)) return;
                            if (source == desktopPid) desktopFrames.Add(at,swap,duration);
                            else if (family.Contains(source)) application.Add(at,source + "/" + swap,duration);
                        }
                    }
                }
                catch (Exception ex) { Report(child, ex.Message); }
                finally { lock (gate) if (ReferenceEquals(process,child) && !permissionDenied) status="Сбор FPS остановлен."; }
            });
            errorReader = Task.Run(async () => {
                try
                {
                    string? line;
                    while ((line=await child.StandardError.ReadLineAsync())!=null)
                        if (!string.IsNullOrWhiteSpace(line)) Report(child,line);
                }
                catch (IOException) { }
            });
        }
        catch (Exception ex) { lock(gate) status="FPS недоступен: "+ex.Message; }
    }

    private void Report(Process child, string text)
    {
        lock (gate)
        {
            if (!ReferenceEquals(process,child)) return;
            if (IsAccessError(text)) permissionDenied = true;
            status = permissionDenied ? AccessMessage : "FPS: " + text[..Math.Min(text.Length,220)];
        }
    }

    public (double? Fps,double? Time,double? Low) Read(bool desktop)
    {
        lock (gate) return (desktop ? desktopFrames : application).Read(EventTime(Stopwatch.GetTimestamp()));
    }
    private void Stop()
    {
        var child=process;process=null;if(child==null)return;
        try
        {
            if(!child.HasExited)
            {
                // Stop only the private ETW session created by this instance.
                var stop=new ProcessStartInfo(Extract()){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden};
                foreach(var a in new[]{"--session_name",session,"--terminate_existing_session"})stop.ArgumentList.Add(a);
                using var command=Process.Start(stop);command?.WaitForExit(1500);
                if(!child.WaitForExit(1500))child.Kill();
            }
        }catch{}finally{try{Task.WaitAll(new[]{reader??Task.CompletedTask,errorReader??Task.CompletedTask},1000);}catch{}child.Dispose();}
    }
    public void Dispose()=>Stop();
}
