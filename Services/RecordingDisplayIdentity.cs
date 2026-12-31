using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace GraphiteCompanion.Services;

internal static class RecordingDisplayIdentity
{
    internal sealed record Display(string Name, string Path, string? Identity);

    // QueryDisplayConfig supplies the device interface path. Read the cached
    // EDID, including for previously connected ports, without opening a device.
    internal static string? Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('|')) return null;
        var parts = path.Split('#');
        if (parts.Length != 4 || !parts[0].Equals(@"\\?\DISPLAY", StringComparison.OrdinalIgnoreCase) ||
            !ValidComponent(parts[1]) || !ValidComponent(parts[2])) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                $@"SYSTEM\CurrentControlSet\Enum\DISPLAY\{parts[1]}\{parts[2]}\Device Parameters");
            return key?.GetValue("EDID") is byte[] edid ? Parse(edid) : null;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }

        static bool ValidComponent(string part) => part.Length is > 0 and <= 200 &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c is '&' or '_' or '-');
    }

    private static bool ValidBlock(ReadOnlySpan<byte> block)
    {
        int sum = 0;
        foreach (byte value in block) sum += value;
        return sum % 256 == 0;
    }

    internal static string? Parse(ReadOnlySpan<byte> edid)
    {
        ReadOnlySpan<byte> header = [0, 255, 255, 255, 255, 255, 255, 0];
        if (edid.Length < 128 || !edid.StartsWith(header) || edid[18] != 1 || !ValidBlock(edid[..128])) return null;
        // Manufacturer and product code scope serials to the monitor model.
        string model = Convert.ToHexString(edid[8..12]);
        static string Hash(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));
        for (int offset = 54; offset <= 108; offset += 18)
        {
            var block = edid.Slice(offset, 18);
            if (BinaryPrimitives.ReadUInt32BigEndian(block) != 0xff || block[4] != 0) continue;
            var text = block[5..];
            int end = text.IndexOfAny((byte)0, (byte)10);
            if (end >= 0) text = text[..end];
            if (text.ContainsAnyExceptInRange((byte)32, (byte)126)) continue;
            string serial = Encoding.ASCII.GetString(text).Trim().ToUpperInvariant();
            if (serial.Length >= 3 && serial.Any(char.IsAsciiLetterOrDigit) && serial.Any(c => c != serial[0]) &&
                serial is not ("N/A" or "NONE" or "UNKNOWN" or "DEFAULT" or "SERIAL NUMBER" or "12345678" or "123456789"))
                return "serial:" + Hash(model + ":text:" + serial);
        }
        uint number = BinaryPrimitives.ReadUInt32LittleEndian(edid[12..]);
        if (number is not (1 or 12345678 or 123456789) && number != edid[12] * 0x01010101u)
            return "serial:" + Hash(model + ":number:" + number.ToString("X8"));

        // Some screens report 01010101 and an empty descriptor. Never treat
        // these placeholders as a serial. Require the complete EDID instead.
        if (edid.Length != (edid[126] + 1) * 128) return null;
        for (int offset = 128; offset < edid.Length; offset += 128)
            if (!ValidBlock(edid.Slice(offset, 128))) return null;
        return "edid:" + Convert.ToHexString(SHA256.HashData(edid));
    }

    // Resolve the complete topology at once. Logical keys own the selection,
    // settings and replay history. DISPLAY numbers and port paths may change.
    internal static Dictionary<string, string> Resolve(IReadOnlyList<Display> live,
        Dictionary<string, string>? paths, Dictionary<string, string>? identities,
        List<string>? selected, Func<string, string?> readLegacy, ISet<string>? conflicts = null)
    {
        paths ??= new();
        identities ??= new();
        var result = new Dictionary<string, string>();
        var keys = paths.Keys.Union(identities.Keys).ToArray();
        var used = new HashSet<string>();
        var saved = keys.ToDictionary(key => key, key =>
            identities.TryGetValue(key, out string? id) ? id : readLegacy(paths[key]));
        foreach (var screen in live)
        {
            bool Exact(string key) => screen.Path.Length > 0 &&
                string.Equals(paths.GetValueOrDefault(key), screen.Path, StringComparison.OrdinalIgnoreCase);
            bool Selected(string key) => selected?.Contains(key) == true;
            bool unique = screen.Identity != null && conflicts?.Contains(screen.Identity) != true &&
                live.Count(d => d.Identity == screen.Identity) == 1 &&
                !live.Any(d => d.Identity == null && (string.IsNullOrEmpty(d.Path) || SameModel(d.Path, screen.Path)));
            var matches = keys.Where(key =>
                saved[key] == null ? Exact(key) : saved[key] == screen.Identity && (Exact(key) || unique)).ToArray();
            // The port may already belong to an older, unselected alias for
            // this very monitor. Keep the selected key, even across a reboot.
            var wanted = matches.Where(Selected).ToArray();
            string? key = wanted.FirstOrDefault(Exact) ?? (wanted.Length == 1 ? wanted[0] : null);
            // After a toggle-off, a persisted profile still takes precedence
            // over an older alias inferred only from the OS registry.
            var remembered = matches.Where(identities.ContainsKey).ToArray();
            if (key == null && wanted.Length == 0 && remembered.Length == 1) key = remembered[0];
            key ??= matches.FirstOrDefault(k => !Selected(k) && Exact(k));
            if (key == null && matches.Length == 1 && !Selected(matches[0])) key = matches[0];
            if (key == null || !used.Add(key))
            {
                key = screen.Name;
                for (int i = 1; saved.ContainsKey(key) || used.Contains(key); i++)
                    key = screen.Name + (i == 1 ? "-new" : "-" + i);
                used.Add(key);
            }
            result.Add(screen.Name, key);
        }
        return result;

        static bool SameModel(string other, string current)
        {
            var fields = current.Split('#');
            return fields.Length > 1 && other.Contains("#" + fields[1] + "#", StringComparison.OrdinalIgnoreCase);
        }
    }
}
