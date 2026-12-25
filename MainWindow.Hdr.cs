using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GraphiteCompanion.Services;
using GraphiteCompanion.Controls;
using System.Collections.Generic;

namespace GraphiteCompanion;

public partial class MainWindow
{
    private HdrSession hdr = null!;
    private bool refreshingHdrDisplays;
    private sealed record HdrChoice(string? Key, string Label)
    {
        public override string ToString() => Label;
    }
    private readonly DispatcherTimer hdrTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? hdrError;

    private void InitializeHdr()
    {
        settings.HdrRestorePending ??= new();
        hdr = new HdrSession(HdrDisplays.Read, HdrDisplays.Set, () => settings.HdrDisplayKey,
            settings.HdrRestorePending, ScheduleSave);
        HdrDisplayBox.DropDownOpened += (_, _) => RefreshHdrDisplays();
        settings.HdrApps ??= new();
        settings.HdrAppNames ??= new();
        settings.HdrAppAlternatePaths ??= new();

        hdrTimer.Tick += (_, _) => CheckHdr();
        RefreshHdrRules();
    }

    private void HdrExpanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource != sender || hdr == null) return;
        RefreshHdrDisplays();
        HdrList.ItemsSource = ConfiguredHdrApps(true).ToList();
    }

    private void RefreshHdrDisplays()
    {
        refreshingHdrDisplays = true;
        try
        {
            var choices = HdrDisplays.Read().Select(t => new HdrChoice(t.Key, t.Label)).ToList();
            var selected = choices.Find(c => string.Equals(c.Key, settings.HdrDisplayKey, StringComparison.OrdinalIgnoreCase));
            if (selected == null)
            {
                selected = new(settings.HdrDisplayKey, settings.HdrDisplayKey != null
                    ? settings.HdrDisplayLabel + " (отключён)" : choices.Count == 0 ? "Нет доступных HDR-мониторов" : "Выберите монитор…");
                choices.Insert(0, selected);
            }
            HdrDisplayBox.ItemsSource = choices;
            HdrDisplayBox.SelectedItem = selected;
        }
        catch (Exception ex) { tray.Notify("Мониторы HDR", ex.Message); }
        finally { refreshingHdrDisplays = false; }
    }

    private void HdrDisplayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (refreshingHdrDisplays || HdrDisplayBox.SelectedItem is not HdrChoice { Key: not null } choice) return;
        try { hdr.Update(false); }
        catch (Exception ex) { tray.Notify("Смена монитора HDR", ex.Message); RefreshHdrDisplays(); return; }
        settings.HdrDisplayKey = choice.Key;
        settings.HdrDisplayLabel = choice.Label;
        ScheduleSave();
        CheckHdr();
        RefreshHdrDisplays();
    }

    private IEnumerable<HdrProgram> ConfiguredHdrApps(bool icons)
    {
        foreach (string key in settings.HdrApps.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string path = Path.IsPathFullyQualified(key) ? key : "";
            string file = Path.GetFileName(key);
            string name = settings.HdrAppNames.GetValueOrDefault(key) ?? file;
            yield return new(name,file,path,"В списке HDR") { Icon = icons ? HdrAppCatalog.ReadIcon(path) : null,
                OtherPaths = settings.HdrAppAlternatePaths.GetValueOrDefault(key) ?? Array.Empty<string>() };
        }
    }

    private void RefreshHdrRules()
    {
        HdrList.ItemsSource = ConfiguredHdrApps(HdrList.IsVisible).ToList();
        hdrTimer.Interval = TimeSpan.FromSeconds(1);
        CheckHdr();
    }

    private bool AnyHdrAppRunning()
    {
        if (settings.HdrApps.Count == 0) return false;
        var rules = settings.HdrApps.Where(key => !string.IsNullOrWhiteSpace(key))
            .SelectMany(key => (settings.HdrAppAlternatePaths.GetValueOrDefault(key) ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p)).Prepend(key))
            .ToLookup(key => Path.GetFileNameWithoutExtension(key), StringComparer.OrdinalIgnoreCase);
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    var matches = rules[process.ProcessName];
                    if (matches.Any(key => !Path.IsPathFullyQualified(key))) return true;
                    if (matches.Any() && HdrAppCatalog.ProcessPath(process.Id) is string path &&
                        matches.Contains(path, StringComparer.OrdinalIgnoreCase)) return true;
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return false;
    }

    private void CheckHdr()
    {
        try
        {
            hdr.Update(settings.HdrDisplayKey != null && AnyHdrAppRunning());
            hdrError = null;
            hdrTimer.Interval = TimeSpan.FromSeconds(1);
            if (!hdr.HasPendingRestore && (settings.HdrDisplayKey == null || settings.HdrApps.Count == 0)) hdrTimer.Stop();
            else hdrTimer.Start();
        }
        catch (Exception ex)
        {
            if (hdrError != ex.Message) tray.Notify("Автоматический HDR", ex.Message);
            hdrError = ex.Message;
            hdrTimer.Interval = TimeSpan.FromSeconds(5);
            hdrTimer.Start();
        }
    }

    private void ToggleHdr()
    {
        try { tray.Notify("HDR", hdr.Toggle(AnyHdrAppRunning()) ? "Включён" : "Выключен"); }
        catch (Exception ex) { tray.Notify("Переключение HDR", ex.Message); }
    }

    private void AddHdrApp(object sender, RoutedEventArgs e)
    {
        var picker = new HdrAppPicker(this, ConfiguredHdrApps(true));
        if (picker.ShowDialog() != true) return;
        var chosen = picker.Chosen.ToList();
        settings.HdrApps = chosen.Select(p => p.RuleKey).ToList();
        settings.HdrAppAlternatePaths = chosen.Where(p=>p.OtherPaths.Length>0)
            .ToDictionary(p=>p.RuleKey,p=>p.OtherPaths,StringComparer.OrdinalIgnoreCase);
        settings.HdrAppNames = chosen.ToDictionary(p => p.RuleKey, p => p.Name, StringComparer.OrdinalIgnoreCase);
        ScheduleSave();
        RefreshHdrRules();
    }

    private void RemoveHdrApp(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string name } && settings.HdrApps.Remove(name))
        {
            settings.HdrAppNames.Remove(name);
            settings.HdrAppAlternatePaths.Remove(name);
            ScheduleSave();
            RefreshHdrRules();
        }
    }

    private void StopHdr()
    {
        hdrTimer.Stop();
        try { hdr.Update(false); }
        catch (Exception ex) { SettingsStore.LogError(ex); }
    }
}
