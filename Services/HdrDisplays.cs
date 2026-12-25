using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace GraphiteCompanion.Services;

internal readonly record struct HdrTarget(long Adapter, uint Id, bool Modern, bool Enabled, string Key, string Label);

internal static class HdrDisplays
{
    // DISPLAYCONFIG_PATH_INFO contains a 20-byte source and a 48-byte target.
    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct Path
    {
        [FieldOffset(0)] public long SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(20)] public long Adapter;
        [FieldOffset(28)] public uint Target;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct Mode { private uint type; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Packet
    {
        public int Type, Size;
        public long Adapter;
        public uint Target, Flags, Encoding, Bits, ActiveMode;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public int Type, Size;
        public long Adapter;
        public uint Id, Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public int Type, Size;
        public long Adapter;
        public uint Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [DllImport("user32", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetTargetName(ref TargetName info);
    [DllImport("user32", EntryPoint = "DisplayConfigGetDeviceInfo")] private static extern int GetSourceName(ref SourceName info);

    [DllImport("user32")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32")] private static extern int QueryDisplayConfig(uint flags, ref uint count, [Out] Path[] paths, ref uint modes, [Out] Mode[] info, IntPtr topology);
    [DllImport("user32")] private static extern int DisplayConfigGetDeviceInfo(ref Packet info);
    [DllImport("user32")] private static extern int DisplayConfigSetDeviceInfo(ref Packet info);

    // No HDR capability requirement for recording. Mirrored outputs share
    // a source, so use the sorted set of target paths as its identity.
    internal static Dictionary<string, (string Key, string Label)> RecordingDisplays()
    {
        var result = new Dictionary<string, (string, string)>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, SortedDictionary<string, string>>();
        if (GetDisplayConfigBufferSizes(2, out uint count, out uint modes) != 0) return result;
        var paths = new Path[count];
        if (QueryDisplayConfig(2, ref count, paths, ref modes, new Mode[modes], IntPtr.Zero) != 0) return result;
        for (int i = 0; i < count; i++)
        {
            var p = paths[i];
            var source = new SourceName { Type = 1, Size = Marshal.SizeOf<SourceName>(), Adapter = p.SourceAdapter, Id = p.SourceId };
            var target = new TargetName { Type = 2, Size = Marshal.SizeOf<TargetName>(), Adapter = p.Adapter, Id = p.Target };
            if (GetSourceName(ref source) != 0 || GetTargetName(ref target) != 0 || string.IsNullOrEmpty(target.DevicePath)) continue;
            if (!groups.TryGetValue(source.Name, out var group)) groups[source.Name] = group = new(StringComparer.OrdinalIgnoreCase);
            group[target.DevicePath] = target.FriendlyName;
        }
        foreach (var (name, group) in groups) result[name] = (string.Join("|", group.Keys), string.Join(" / ", group.Values));
        return result;
    }

    public static List<HdrTarget> Read()
    {
        const uint activePaths = 2;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int rc = GetDisplayConfigBufferSizes(activePaths, out uint count, out uint modes);
            if (rc != 0) throw new Win32Exception(rc);
            var paths = new Path[count];
            rc = QueryDisplayConfig(activePaths, ref count, paths, ref modes, new Mode[modes], IntPtr.Zero);
            if (rc == 122) continue;
            if (rc != 0) throw new Win32Exception(rc);
            var result = new List<HdrTarget>();
            for (int i = 0; i < count; i++)
            {
                var p = new Packet { Type = 15, Size = 36, Adapter = paths[i].Adapter, Target = paths[i].Target };
                bool modern = DisplayConfigGetDeviceInfo(ref p) == 0;
                if (!modern)
                {
                    p.Type = 9;
                    p.Size = 32;
                    if (DisplayConfigGetDeviceInfo(ref p) != 0) continue;
                }
                uint supported = modern ? 16u : 1u;
                if ((p.Flags & (supported | 8u)) != supported) continue;
                var name = new TargetName { Type = 2, Size = Marshal.SizeOf<TargetName>(), Adapter = p.Adapter, Id = p.Target };
                if (GetTargetName(ref name) != 0 || string.IsNullOrWhiteSpace(name.DevicePath)) continue;
                var source = new SourceName { Type = 1, Size = Marshal.SizeOf<SourceName>(), Adapter = paths[i].SourceAdapter, Id = paths[i].SourceId };
                string label = GetSourceName(ref source) == 0 ? source.Name.Replace(@"\\.\DISPLAY", "Экран ") : "Экран";
                if (!string.IsNullOrWhiteSpace(name.FriendlyName)) label += " · " + name.FriendlyName;
                result.Add(new(p.Adapter, p.Target, modern, (p.Flags & (modern ? 32u : 2u)) != 0, name.DevicePath, label));
            }
            return result;
        }
        throw new Win32Exception(122);
    }

    internal static List<HdrTarget> Selected(List<HdrTarget> displays, string? key)
    {
        var matches = displays.FindAll(t => string.Equals(t.Key, key, StringComparison.OrdinalIgnoreCase));
        if (matches.Count > 1) throw new InvalidOperationException("Windows вернула одинаковый идентификатор для двух мониторов.");
        return matches;
    }

    public static void Set(HdrTarget target, bool enabled)
    {
        var p = new Packet { Type = target.Modern ? 16 : 10, Size = 24, Adapter = target.Adapter, Target = target.Id, Flags = enabled ? 1u : 0u };
        int rc = DisplayConfigSetDeviceInfo(ref p);
        if (rc != 0) throw new Win32Exception(rc);
    }
}
