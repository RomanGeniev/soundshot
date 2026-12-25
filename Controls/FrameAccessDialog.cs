using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;

namespace GraphiteCompanion.Controls;

internal sealed class FrameAccessDialog : ThemedDialog
{
    private static readonly SecurityIdentifier Group = new("S-1-5-32-559");

    public FrameAccessDialog(Window owner) : base(owner,"Доступ к измерению FPS",440)
    {
        Body.Children.Add(MonitorUi.Text("Windows запросит разрешение администратора, чтобы добавить вашу учётную запись в группу пользователей журналов производительности. После этого сохраните работу, выйдите из Windows и войдите снова. Это действие нужно один раз."));
        Actions(Button("Разрешить", "AccentButton", () => DialogResult = true));
    }

    internal enum Role { NeedsGrant, NextSignIn, Active }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetLocalGroupGetMembers(string? server, string group, int level,
        out IntPtr data, int preferredBytes, out int count, out int total, ref UIntPtr resume);
    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr data);

    internal const string NextSignIn = "Доступ к FPS уже предоставлен. Для его применения сохраните работу, выйдите из Windows и войдите снова.";
    private static string LocalGroupName()
    {
        string name = Group.Translate(typeof(NTAccount)).Value;
        return name[(name.LastIndexOf('\\') + 1)..];
    }

    internal static Role Access()
    {
        using var current = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(current);
        if (principal.IsInRole(Group) || principal.IsInRole(WindowsBuiltInRole.Administrator)) return Role.Active;
        // Windows applies permanent group grants to the user's next logon token.
        if (current.User is not { } user) return Role.NeedsGrant;
        try
        {
            string name = LocalGroupName();
            UIntPtr resume = UIntPtr.Zero;
            int result;
            do
            {
                result = NetLocalGroupGetMembers(null, name, 0, out var data, -1, out int count, out _, ref resume);
                try
                {
                    if (result != 0 && result != 234) break;
                    for (int i = 0; i < count; i++)
                    {
                        var sid = Marshal.ReadIntPtr(data, i * IntPtr.Size);
                        if (sid != IntPtr.Zero && user.Equals(new SecurityIdentifier(sid))) return Role.NextSignIn;
                    }
                }
                finally { if (data != IntPtr.Zero) NetApiBufferFree(data); }
            } while (result == 234);
        }
        catch (IdentityNotMappedException) { }
        return Role.NeedsGrant;
    }

    internal static async Task<string> GrantAsync()
    {
        using var user = WindowsIdentity.GetCurrent();
        string account = user.Name;
        string group = LocalGroupName();
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"net.exe")) {
            UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        foreach (string argument in new[]{"localgroup",group,account,"/add"}) start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows не запустила настройку доступа.");
            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? "Доступ настроен. Сохраните работу, выйдите из Windows и войдите снова." :
                "Windows не добавила пользователя в группу. Если доступ уже настроен, выйдите из Windows и войдите снова. Код " + process.ExitCode + ".";
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return "Запрос доступа отменён."; }
    }
}
