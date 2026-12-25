using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace GraphiteCompanion.Services;

internal sealed record HdrProgram(string Name, string File, string Path, string Source)
{
    public string[] OtherPaths { get; init; } = Array.Empty<string>();
    public ImageSource? Icon { get; init; }
    public string RuleKey => string.IsNullOrEmpty(Path) ? File : Path;
    public string Details => File + "  ·  " + Source;
}

internal sealed class HdrAppCatalog
{
    private readonly Dictionary<string, HdrProgram> programs = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> steamAlternates = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationToken token;
    private readonly Action<IReadOnlyList<HdrProgram>>? publish;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private HdrAppCatalog(CancellationToken token, Action<IReadOnlyList<HdrProgram>>? publish)
    {
        this.token=token;
        this.publish=publish;
    }

    private void Report(bool force = false)
    {
        if (publish == null || programs.Count == 0 || !force && elapsed.ElapsedMilliseconds < 350) return;
        publish(programs.Values.ToArray());
        elapsed.Restart();
    }

    internal static IReadOnlyList<HdrProgram> Load(CancellationToken token, Action<IReadOnlyList<HdrProgram>>? progress = null)
    {
        var catalog = new HdrAppCatalog(token,progress);
        catalog.Running();
        catalog.Report(true);
        try { catalog.SteamLibraries(); } catch (Exception ex) when (Recoverable(ex)) { }
        catalog.Installed();
        try { catalog.PackagedApps(); } catch (Exception ex) when (Recoverable(ex)) { }
        catalog.Shortcuts();
        return catalog.programs.Values.OrderBy(p => p.Source != "Запущено")
            .ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal static ImageSource? ReadIcon(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            var image = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32,32));
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (Recoverable(ex)) { return null; }
    }

    private static bool Recoverable(Exception ex) => ex is not OperationCanceledException and not OutOfMemoryException;
    private static string Product(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return info.FileDescription?.Trim() is { Length: > 0 } name ? name : System.IO.Path.GetFileNameWithoutExtension(path);
        }
        catch (Exception ex) when (Recoverable(ex)) { return System.IO.Path.GetFileNameWithoutExtension(path); }
    }

    private static bool Executable(string path) =>
        path.Length > 0 && !path.StartsWith(@"\\",StringComparison.Ordinal) &&
        Path.IsPathFullyQualified(path) && path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    internal static HdrProgram FromFile(string path) =>
        new(Product(path), Path.GetFileName(path), path, "Файл") { Icon = ReadIcon(path) };

    private void Add(string path, string? title, string source)
    {
        token.ThrowIfCancellationRequested();
        if (!Executable(path) || steamAlternates.Contains(path)) return;
        var file = Path.GetFileName(path);
        var exe = Path.GetFileNameWithoutExtension(file);
        if (exe.StartsWith("unins",StringComparison.OrdinalIgnoreCase) || exe.Contains("crash",StringComparison.OrdinalIgnoreCase)
            || exe.Equals("Update",StringComparison.OrdinalIgnoreCase) || exe.Equals("setup",StringComparison.OrdinalIgnoreCase)
            || exe.Equals("msiexec",StringComparison.OrdinalIgnoreCase) || exe.Equals("rundll32",StringComparison.OrdinalIgnoreCase)) return;
        if (!programs.ContainsKey(path))
        {
            string name = string.IsNullOrWhiteSpace(title) ? Product(path) : title.Trim();
            programs.Add(path, new(name, file, path, source){ Icon = ReadIcon(path) });
            Report();
        }
    }

    [DllImport("kernel32",SetLastError=true)]
    private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(int access, bool inherit, int processId);
    [DllImport("kernel32", CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern bool QueryFullProcessImageName(Microsoft.Win32.SafeHandles.SafeProcessHandle process, int flags, StringBuilder name, ref int size);

    internal static string? ProcessPath(int pid)
    {
        using var handle=OpenProcess(0x1000, false, pid);
        if (handle.IsInvalid) return null;
        int size=32768;
        var path=new StringBuilder(size);
        return QueryFullProcessImageName(handle,0,path,ref size) ? path.ToString() : null;
    }

    private void Running()
    {
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero || process.Id == Environment.ProcessId) continue;
                    string path = ProcessPath(process.Id) ?? "";
                    Add(path, null, "Запущено");
                }
                catch (Exception ex) when (Recoverable(ex)) { }
            }
        }
    }

    private void Installed()
    {
        foreach (var hive in new[]{RegistryHive.CurrentUser, RegistryHive.LocalMachine})
        foreach (var view in new[]{RegistryView.Registry64, RegistryView.Registry32})
        {
            using var root = RegistryKey.OpenBaseKey(hive,view);
            Visit(root, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths", (key, _) =>
                Add((key.GetValue("") as string ?? "").Trim('"'), null, "Установлено"));
            Visit(root, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", (key,id) =>
            {
                if (key.GetValue("DisplayName") is not string name || key.GetValue("SystemComponent") is 1) return;
                if (id.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase)) return;
                string icon = (key.GetValue("DisplayIcon") as string ?? "").Trim();
                string path = Regex.Replace(icon, @",\s*-?\d+\s*$", "").Trim('"');
                Add(Environment.ExpandEnvironmentVariables(path),name,"Установлено");

            });
        }
    }

    private void Visit(RegistryKey root, string path, Action<RegistryKey,string> visit)
    {
        try
        {
            using var branch = root.OpenSubKey(path);
            if (branch == null) return;
            foreach (var id in branch.GetSubKeyNames())
            {
                token.ThrowIfCancellationRequested();
                try { using var key = branch.OpenSubKey(id); if (key != null) visit(key,id); }
                catch (Exception ex) when (Recoverable(ex)) { }
            }
        }
        catch (Exception ex) when (Recoverable(ex)) { }
    }

    private void PackagedApps()
    {
        var manager = new Windows.Management.Deployment.PackageManager();
        foreach (var package in manager.FindPackagesForUser(""))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (package.IsFramework || package.IsResourcePackage || package.IsBundle) continue;
                string folder = package.InstalledLocation.Path;
                var manifest = System.Xml.Linq.XDocument.Load(Path.Combine(folder,"AppxManifest.xml"));
                foreach (var application in manifest.Descendants().Where(e => e.Name.LocalName == "Application"))
                {
                    string? exe=(string?)application.Attribute("Executable");
                    var visual = application.Elements().FirstOrDefault(e => e.Name.LocalName == "VisualElements");
                    if (visual == null || string.Equals((string?)visual.Attribute("AppListEntry"),"none",StringComparison.OrdinalIgnoreCase)
                        || string.IsNullOrWhiteSpace(exe) || Path.IsPathRooted(exe) || exe.Contains((char)36)) continue;
                    string path=Path.GetFullPath(Path.Combine(folder,exe));
                    if (!path.StartsWith(folder+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) continue;
                    string? label=(string?)visual.Attribute("DisplayName");
                    if (label==null || label.StartsWith("ms-resource:",StringComparison.OrdinalIgnoreCase)) label=package.DisplayName;
                    Add(path,label,"Приложение Windows");
                }
            }
            catch (Exception ex) when (Recoverable(ex)) { }
        }
    }

    private void SteamLibraries()
    {
        using var settings = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
        if (settings?.GetValue("SteamPath") is not string steamPath) return;
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };
        var index = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(index))
            foreach (Match match in Regex.Matches(File.ReadAllText(index), "\"path\"\\s*\"([^\"]+)\""))
                libraries.Add(match.Groups[1].Value.Replace(@"\\", @"\"));
        foreach (string library in libraries)
        {
            if (!Path.IsPathFullyQualified(library) || library.StartsWith(@"\\")) continue;
            string apps = Path.Combine(library,"steamapps");
            if (!Directory.Exists(apps)) continue;
            try
            {
                foreach (string manifest in Directory.EnumerateFiles(apps,"appmanifest_*.acf"))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        string data=File.ReadAllText(manifest);
                        string title=Regex.Match(data, "\"name\"\\s*\"([^\"]+)\"").Groups[1].Value;
                        string folder=Regex.Match(data, "\"installdir\"\\s*\"([^\"]+)\"").Groups[1].Value;
                        if (title.Length > 0 && folder.Length > 0 && folder == Path.GetFileName(folder))
                            Steam(Path.Combine(apps,"common",folder),title);
                    }
                    catch (Exception ex) when (Recoverable(ex)) { }
                }
            }
            catch (Exception ex) when (Recoverable(ex)) { }
        }
    }

    private void Steam(string folder, string name)
    {
        if (!Directory.Exists(folder)) return;
        var folders = new List<string>{folder, Path.Combine(folder,"bin"),Path.Combine(folder,"bin","win64"),Path.Combine(folder,"game","bin","win64"),
            Path.Combine(folder,"steam"),Path.Combine(folder,"platform","steam")};
        foreach (var sub in Directory.EnumerateDirectories(folder).Take(100))
            folders.Add(Path.Combine(sub,"Binaries","Win64"));
        var candidates = folders.Where(Directory.Exists).SelectMany(d => Directory.EnumerateFiles(d,"*.exe").Take(80))
            .Where(p => !Regex.IsMatch(Path.GetFileNameWithoutExtension(p),"unins|crash|vconsole|driver|redist|setup|installer|updater|benchmark|server|checkenv|^8za(?:_v\\d+)?$|^7za$|webhelper",RegexOptions.IgnoreCase)).ToList();
        string compact=Regex.Replace(name,@"[^\p{L}\d]","").ToLowerInvariant();
        string initials=string.Concat(Regex.Matches(name,@"[\p{L}\d]+").Select(w=>w.Value[0])).ToLowerInvariant();
        string installName=Path.GetFileName(folder);
        bool GameBinary(string path)
        {
            string exe=Path.GetFileNameWithoutExtension(path);
            return new[]{initials,compact,installName}.Any(n=>string.Equals(exe,n,StringComparison.OrdinalIgnoreCase));
        }
        // Some Steam games ship a small launcher and the renderer under the same name.
        // One choice follows both paths throughout the hand-off.
        var main=candidates.Where(GameBinary).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (main.Count == 0 && candidates.Count == 1) main.Add(candidates[0]);
        if (main.Count != 0)
        {
            string path=main[0];
            foreach (var other in main.Skip(1)) { programs.Remove(other); steamAlternates.Add(other); }
            programs[path]=new(name,Path.GetFileName(path),path,"Steam") {
                OtherPaths=main.Skip(1).ToArray(), Icon=ReadIcon(path)
            };
            Report();
        }
        foreach (string path in candidates.Except(main,StringComparer.OrdinalIgnoreCase))
            Add(path,Product(path),"Steam · "+name);
    }
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int length, IntPtr ignored, uint flags);
    }

    private void Shortcuts()
    {
        var type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"));
        if (type == null) return;
        var opts = new EnumerationOptions {RecurseSubdirectories=true, MaxRecursionDepth=5, IgnoreInaccessible=true, AttributesToSkip=FileAttributes.ReparsePoint};
        foreach (var special in new[]{Environment.SpecialFolder.Programs,Environment.SpecialFolder.CommonPrograms})
        {
            string folder=Environment.GetFolderPath(special);
            if (!Directory.Exists(folder)) continue;
            try
            {
                foreach (var file in Directory.EnumerateFiles(folder,"*.lnk",opts))
                {
                    token.ThrowIfCancellationRequested();
                    object? shortcut = null;
                    try
                    {
                        shortcut=Activator.CreateInstance(type);
                        if (shortcut == null) continue;
                        ((IPersistFile)shortcut).Load(file,0);
                        var path=new StringBuilder(2048);
                        ((IShellLinkW)shortcut).GetPath(path,path.Capacity,IntPtr.Zero,0);
                        Add(path.ToString(),Path.GetFileNameWithoutExtension(file),"Меню «Пуск»");
                    }
                    catch (Exception ex) when (Recoverable(ex)) { }
                    finally { if (shortcut != null) Marshal.FinalReleaseComObject(shortcut); }
                }
            }
            catch (Exception ex) when (Recoverable(ex)) { }
        }
    }
}
