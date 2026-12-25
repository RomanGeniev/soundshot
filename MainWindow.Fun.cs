using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using GraphiteCompanion.Audio;
using GraphiteCompanion.Controls;
using GraphiteCompanion.Models;
using GraphiteCompanion.Services;

namespace GraphiteCompanion
{
    // AutoEq presets, per-program volume and overlay.
    public partial class MainWindow
    {
        private int mixerTick;
        private long nextMixerLog;
        private bool mixerUnavailable;

        // A temporary loss of the audio endpoint can fail both polling paths.
        // Leave the stored mix intact and retry on the next poll.
        private void ReportMixerIssue(Exception error)
        {
            long now=Environment.TickCount64;
            if(now<nextMixerLog)return;
            nextMixerLog=now+60000;
            SettingsStore.LogError(error);
        }

        /// <summary>Called from the 1-second poll timer.</summary>
        private void FunTick()
        {
            // re-apply remembered program volumes every 3 s (only if the user set any)
            if (++mixerTick % 3 == 0 && session != null && settings.AppVolumes.Count > 0)
            {
                try { AppVolumeMixer.ApplyRemembered(session.Info.Id, settings.AppVolumes); }
                catch (Exception ex) { ReportMixerIssue(ex); }
            }
        }

        // ===================== AutoEq =====================

        private void AutoEq_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new AutoEqWindow(this);
            if (dlg.ShowDialog() != true || dlg.ResultBands == null) return;
            string name = dlg.ResultName.Length > 40 ? dlg.ResultName[..40] : dlg.ResultName;
            settings.Custom.RemoveAll(c => c.Name == name);
            settings.Custom.Add(new CustomPreset { Name = name, Bands = dlg.ResultBands });
            settings.ActiveCustom = name;
            RefreshCustomList();
            LoadPresetToUi();
            ScheduleSave();
            NotifyChange("Пресет добавлен", "", name);
        }

        // ===================== Per-program volume =====================

        private long nextAppPoll;
        private string? homeDeviceId;
        private List<AppVolumeInfo> homeLevels = new();

        private void RefreshHomeApps_Click(object sender, RoutedEventArgs e) => RefreshHomeApps(true);

        private void RefreshHomeApps(bool force = false)
        {
            string? id = session?.Info.Id;
            if (id == homeDeviceId && !force &&
                (HomeApps.IsMouseCaptureWithin || Environment.TickCount64 < nextAppPoll)) return;
            nextAppPoll = Environment.TickCount64 + 3000;
            var apps = ReadMixer(id);
            HomeEmpty.Text=mixerUnavailable?"Микшер временно недоступен. Повторяем подключение…":"Здесь появятся приложения, в которых играет звук.";
            if (!force && id == homeDeviceId && apps.Count == homeLevels.Count &&
                apps.Zip(homeLevels).All(x => x.First.Process == x.Second.Process && x.First.Title == x.Second.Title &&
                    x.First.Volume == x.Second.Volume && x.First.Muted == x.Second.Muted && x.First.IconPath == x.Second.IconPath)) return;
            homeDeviceId = id;
            homeLevels = apps;
            HomeEmpty.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DrawMixer(HomeApps, id, apps, true);
        }

        private List<AppVolumeInfo> ReadMixer(string? deviceId)
        {
            mixerUnavailable=false;
            if (deviceId == null) return new();
            try { return AppVolumeMixer.List(deviceId); }
            catch (Exception ex) { mixerUnavailable=true; ReportMixerIssue(ex); return new(); }
        }

        private void RefreshMixer()
        {
            string? id = session?.Info.Id;
            var apps = ReadMixer(id);
            MixerEmpty.Text=mixerUnavailable?"Микшер временно недоступен. Нажмите «Обновить».":"Здесь появятся приложения со звуком. Включите звук и нажмите «Обновить».";
            MixerEmpty.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            DrawMixer(MixerList, id, apps, false);
        }

        internal void DrawMixer(StackPanel host, string? deviceId, List<AppVolumeInfo> apps, bool home, bool compact = false)
        {
            host.Children.Clear();
            foreach (var app in apps)
            {
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = home ? new GridLength(compact ? 1.16 : .88, GridUnitType.Star) : new GridLength(180) });
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                row.Children.Add(AppIcons.Tile(app.IconPath, app.IsSystemSounds));
                var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 8, 0) };
                title.Children.Add(new TextBlock { Text = app.Title, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
                var sub = new TextBlock
                {
                    Text = "громкость запомнена",
                    Visibility = !app.IsSystemSounds && settings.AppVolumes.ContainsKey(app.Process) ? Visibility.Visible : Visibility.Collapsed,
                    FontSize = 11,
                };
                sub.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
                if (!compact) title.Children.Add(sub);
                HelpTips.Set(title,app.Title);
                Grid.SetColumn(title, 1);
                row.Children.Add(title);

                var mute = new System.Windows.Controls.Primitives.ToggleButton
                {
                    IsChecked = app.Muted, Margin = new Thickness(8, 0, 10, 0),
                    Content = new TextBlock { Text = app.Muted ? "" : "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 },
                    ToolTip = "Выключить звук программы",
                };
                mute.SetResourceReference(StyleProperty, "IconToggle");
                Grid.SetColumn(mute, 4);
                row.Children.Add(mute);
                System.Windows.Automation.AutomationProperties.SetName(mute, "Без звука · " + app.Title);

                var slider = new Slider { Value = app.Volume, VerticalAlignment = VerticalAlignment.Center };
                HelpTips.Set(slider, "Громкость только этой программы на выбранном устройстве. Остальные программы не меняются. Для обычных приложений уровень запоминается; 100% убирает дополнительное уменьшение громкости.");
                slider.SetResourceReference(StyleProperty, "VolumeSlider");
                Grid.SetColumn(slider, 2);
                System.Windows.Automation.AutomationProperties.SetName(slider, "Громкость · " + app.Title);
                row.Children.Add(slider);

                var value = new TextBlock { Text = $"{app.Volume}%", TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
                Grid.SetColumn(value, 3);
                row.Children.Add(value);

                string process = app.Process;
                bool syncingSlider=false;
                slider.ValueChanged += (_, ev) =>
                {
                    int v = (int)Math.Round(ev.NewValue);
                    value.Text = $"{v}%";
                    if (syncingSlider) return;
                    void ResetLevel(){
                        syncingSlider=true;
                        try { slider.Value=app.Volume; } finally { syncingSlider=false; }
                        nextAppPoll=0;
                    }
                    if (deviceId == null || session?.Info.Id != deviceId) { ResetLevel(); return; }
                    try { AppVolumeMixer.Set(deviceId, process, v, null); }
                    catch (Exception ex) { ResetLevel();ReportMixerIssue(ex);return; }
                    app.Volume = v;
                    if(home && !compact) nextAppPoll=Environment.TickCount64+3000;
                    if (!app.IsSystemSounds)
                    {
                        if (v == 100) settings.AppVolumes.Remove(process); else settings.AppVolumes[process] = v;
                        sub.Visibility = settings.AppVolumes.ContainsKey(process) ? Visibility.Visible : Visibility.Collapsed;
                        ScheduleSave();
                    }
                };
                mute.Click += (_, _) =>
                {
                    if (deviceId != null && session?.Info.Id == deviceId)
                    {
                        try {
                            AppVolumeMixer.Set(deviceId, process, null, mute.IsChecked==true);
                            app.Muted = mute.IsChecked==true;
                        } catch(Exception ex){ ReportMixerIssue(ex); }
                    }
                    bool m = app.Muted;
                    mute.IsChecked=m;
                    ((TextBlock)mute.Content).Text = m ? "" : "";
                    HelpTips.Set(mute, m ? "Включить звук этой программы. Остальные приложения не изменятся." : "Выключить звук только этой программы. Уровень её громкости сохраняется.");
                };

                HelpTips.Set(mute, app.Muted ? "Включить звук этой программы. Остальные приложения не изменятся." : "Выключить звук только этой программы. Уровень её громкости сохраняется.");

                var card = new Border { MinHeight = compact ? 39 : home ? 50 : 0, Padding = home ? new Thickness(1, 4, 0, 4) : new Thickness(16, 10, 16, 10), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(12), Child = row };
                card.SetResourceReference(Border.BackgroundProperty, "CardBrush");
                if(home && !compact) card.MinHeight=HomePrimary.ActualHeight<308?40:50;
                host.Children.Add(card);
            }
        }

        private void MixerOpen_Click(object sender, RoutedEventArgs e)
        {
            MixerPopup.IsOpen = !MixerPopup.IsOpen;
        }

        private void MixerPopup_Opened(object sender, EventArgs e)
        {
            RefreshMixer();
            MixerRefreshButton.Focus();
        }

        private void MixerClose_Click(object sender, RoutedEventArgs e) => MixerPopup.IsOpen = false;

        private void MixerPopup_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            MixerPopup.IsOpen = false;
            MixerOpenButton.Focus();
            e.Handled = true;
        }

        private void MixerRefresh_Click(object sender, RoutedEventArgs e) => RefreshMixer();

        public string? CurrentDeviceId => session?.Info.Id;

        /// <summary>The overlay switched the Windows output: follow it with the equalizer / presets too.</summary>
        public void SelectDeviceFromOutside(string deviceId)
        {
            settings.DeviceId = deviceId;
            ScheduleSave();
            RefreshDevices(force: true);
            NotifyChange("Звук: " + (session?.Info.Name ?? ""), "");
        }

        // ===================== Overlay (Win+G style) =====================

        private OverlayWindow? overlay;
        private OverlayTimer? countdownTimer;
        private OverlayGamesState? overlayGames;
        public OverlayGamesState OverlayGames=>overlayGames??=new(new GameWallet(settings.GameWallet,next=>{var previous=settings.GameWallet;settings.GameWallet=next;if(SettingsStore.TrySave(settings,out var error))return null;settings.GameWallet=previous;return error??"Ошибка записи настроек";}));
        public OverlayTimer CountdownTimer
        {
            get
            {
                if (countdownTimer == null)
                {
                    countdownTimer = new OverlayTimer();
                    countdownTimer.Completed += () =>
                    {
                        if (shutdownStarted) return;
                        Beeper.TimerFinished();
                        NotifyChange("Время вышло", "\uE916", "Таймер завершён");
                    };
                }
                return countdownTimer;
            }
        }

        public void ToggleOverlay()
        {
            if (regionSelection != null) return;
            if (shutdownStarted) return;
            if (ActivateGameDialog()) return;
            if (overlay?.ActivateOwnedDialog() == true) return;
            if (overlay is { IsVisible: true }) { overlay.Close(); return; }
            overlay = new OverlayWindow(this);
            overlay.Closed += (_, _) => { overlay = null; ScheduleTrim(); if (MixerPopup.IsOpen) RefreshMixer(); };
            overlay.Open();
        }

    }
}
