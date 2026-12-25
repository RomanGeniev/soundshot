using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using GraphiteCompanion.Controls;
using GraphiteCompanion.Models;
using GraphiteCompanion.Services;

namespace GraphiteCompanion;

public partial class MainWindow
{
    private bool syncingOverview;
    private Window? actionSearch;
    private void InitOverview()
    {
        InitFrame();
        PreviewKeyDown += (_, e) =>
        {
            if (WelcomeLayer.Visibility==Visibility.Visible || e.Key != Key.K || Keyboard.Modifiers != ModifierKeys.Control || IsAutoClickerKeyRecording ||
                e.OriginalSource is TextBox || hotkeysEditor != null) return;
            e.Handled = true;
            OpenSearch(this, e);
        };
        HomePrimary.SizeChanged+=(_,_)=>{
            foreach(Border card in HomeApps.Children)card.MinHeight=HomePrimary.ActualHeight<308?40:50;
        };
        AutoClickerChanged += RefreshHomeTool;
        Activated += (_, _) => RefreshOverview();
        ShowOverview();
    }

    private void OpenOverview(object sender, RoutedEventArgs e) => ShowOverview();
    private void Menu_Click(object sender, RoutedEventArgs e) => EditNavigation();
    private void ShowOverview()
    {
        if (navigationButtons == null) return;
        MixerPopup.IsOpen = false;
        layoutPage = "Home";
        StudioSurface.MaxHeight=812;
        UpdateLayoutButton();
        foreach (var b in navigationButtons.Values) b.IsChecked = false;
        Workspace.Visibility = OverviewBack.Visibility = Visibility.Collapsed;
        HomePage.Visibility = Visibility.Visible;
        HomeBack.SetResourceReference(ForegroundProperty,"AccentBrush");
        UpdateMeters();
        RefreshOverview();
        RefreshMonitoringLifetime();
    }

    private void GoTo(string name)
    {
        if (navigationButtons != null && navigationButtons.TryGetValue(name, out var button)) button.IsChecked = true;
    }

    private void HomePage_Click(object sender, RoutedEventArgs e) => GoTo((string)((Button)sender).Tag);
    private void HomeMode_Click(object sender, RoutedEventArgs e)
    {
        if (!initialized) return;
        SelectMode(Enum.Parse<ListeningMode>((string)((RadioButton)sender).Tag),notify:false);
        RefreshOverview();
    }
    private void HomeVolume_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (HomeVolume != null) HomeVolume.Text = $"{e.NewValue:0}%";
        if (!initialized || syncingOverview || session?.HasVolume != true) return;
        SetVolumeFromOutside((int)Math.Round(e.NewValue));
    }
    private void HomeMute_Click(object sender, RoutedEventArgs e) { ToggleMuteFromOutside(); RefreshOverview(); }
    private void HomeMic_Click(object sender, RoutedEventArgs e) { ToggleMicMute(false); RefreshOverview(); }
    private void HomeMixer_Click(object sender, RoutedEventArgs e)
    {
        GoTo("Eq");
        Dispatcher.BeginInvoke(() => { if (IsVisible && layoutPage == "Eq") MixerPopup.IsOpen = true; },DispatcherPriority.Loaded);
    }
    private void HomeHold_Click(object sender, RoutedEventArgs e)
    {
        if (AutoClickerState.Running) StopAutoClicker();
        else
        {
            if (!AutoClickerOptions.HoldEnabled) SetAutoClickerOptions(AutoClickerOptions with { HoldEnabled=true });
            GoTo("AutoClicker");
        }
    }
    private void HomeRecord_Click(object sender, RoutedEventArgs e) => _ = ToggleRecording();
    private void HomeShot_Click(object sender, RoutedEventArgs e) => _ = TakeScreenshot();

    private void RefreshOverview()
    {
        if (layoutPage != "Home" || shutdownStarted) return;
        RefreshHomeApps();
        var state=GetQuickState();
        HomeDevice.Text = state.Device;
        HelpTips.Set(HomeDevice,state.Device);
        int left=state.Device.IndexOf('('), right=state.Device.LastIndexOf(')');
        if (left>=0 && right>left) HomeDevice.Text=state.Device[(left+1)..right];
        HomeDevice.FontSize = Caption.ActualWidth < 970 ? 19 : 23;
        bool connected=session?.HasVolume == true;
        HomeConnection.Text = !connected ? "Выберите устройство в разделе звука" :
            (state.Muted ? "Без звука" : "Подключено") + (state.Battery is int level ? $"   ·   {level}% заряда" : "");
        HomeGames.IsChecked = state.Mode == ListeningMode.Games;
        HomeMusic.IsChecked = state.Mode == ListeningMode.Music;
        HomeMovies.IsChecked = state.Mode == ListeningMode.Movies;
        HomeLevel.IsEnabled = HomeMute.IsEnabled = connected;
        syncingOverview=true;
        try
        {
            if (!HomeLevel.IsMouseCaptureWithin) HomeLevel.Value=state.Volume;
            HomeVolume.Text=connected ? $"{HomeLevel.Value:0}%" : "—";
            HomeMute.Content=state.Muted ? "\uE74F" : "\uE995";
            string muteHint=state.Muted ? "Включить звук" : "Выключить звук";
            HelpTips.Set(HomeMute,muteHint);
            AutomationProperties.SetName(HomeMute,muteHint);
            HomeMic.IsEnabled=state.HasMic;
            HomeMic.IsChecked=state.HasMic && !state.MicMuted;
            AutomationProperties.SetName(HomeMic,!state.HasMic?"Вход недоступен":state.MicMuted?"Микрофон выключен":"Микрофон включён");
            HelpTips.Set(HomeMic,"Включить или выключить микрофон Windows. Полоска показывает установленную громкость входа.");
            HomeMicBar.Fraction=state.HasMic && !state.MicMuted ? MicVolumeSlider.Value / 100 : 0;
            HomeMicValue.Text=state.HasMic ? $"{MicVolumeSlider.Value:0}%" : "—";
        }
        finally { syncingOverview=false; }
        RefreshHomeTool();
        RefreshHomeMetrics();
        UpdateHomeReplay();
    }

    private void RefreshHomeTool()
    {
        if (layoutPage != "Home") return;
        var options=AutoClickerOptions;
        var current=AutoClickerState;
        HomeToolTitle.Text=options.HoldEnabled ? "Автозажим" : "Автокликер";
        HomeToolKey.Text=HotkeyLabel("autoclicker");
        HomeKeys.Text=options.HoldEnabled ? HoldKeys.Label(options.HeldKeys) : $"Интервал {options.IntervalMs} мс";
        if (string.IsNullOrEmpty(HomeKeys.Text)) HomeKeys.Text="Добавить кнопки";
        HomeToolState.Text=current.Running ? "Остановить   ·   Esc" : options.HoldEnabled ? "Настроить кнопки  →" : "Настроить автозажим  →";
        HelpTips.Set(HomeKeys,HomeKeys.Text);
    }

    private void RefreshHomeMetrics()
    {
        if (layoutPage != "Home") return;
        string Read(string id)
        {
            if (metricsSnapshot==null || DateTime.UtcNow-metricsSnapshot.Timestamp>TimeSpan.FromSeconds(10)) return "—";
            var m=metricsSnapshot.Values.Find(v=>v.Id==id);
            return m?.Value is double v && double.IsFinite(v)?$"{v:0}{m.Unit}":"—";
        }
        HomeCpu.Text=Read("system/cpu");HomeGpu.Text=Read("system/gpu/load");HomeRam.Text=Read("system/memory/load");
    }

    private void UpdateHomeReplay()
    {
        if (HomePage == null) return;
        var selected=SelectedMonitors.ToList();
        var m=selected.FirstOrDefault(x=>x.Device==recentFullScreen) ?? selected.FirstOrDefault(x=>x.Primary) ?? selected.FirstOrDefault();
        if (m == null || svcs.GetValueOrDefault(m.Device)?.CanSaveReplay != true)
            m = ReplayableMonitors.OrderByDescending(x => svcs[x.Device].BufferReceivingFrames).FirstOrDefault() ?? m;
        var service=m==null?null:svcs.GetValueOrDefault(m.Device);
        int seconds=service?.BufferedSeconds??0;
        bool receiving=service?.BufferReceivingFrames==true;
        bool available=ReplayActive;
        string duration=$"{seconds/60:00}:{seconds%60:00}";
        string status=!settings.ReplayEnabled?"Повторы выключены":MissingDisplay?"Выбранный экран недоступен":
            !receiving?available?"Восстановление · откат доступен":"Ожидание кадров…":
            seconds>=settings.ReplaySeconds?"Откат готов":$"Накопление · до {DurationLabel(settings.ReplaySeconds)}";
        if (!receiving && !available && RecStatus.Text.StartsWith("Не удалось")) status=RecStatus.Text;
        if (receiving && service?.AudioWarning is string warning) status=warning;
        NavigationHint.Visibility=layoutPage=="Home"?Visibility.Collapsed:Visibility.Visible;
        NavigationHint.Text=available ? $"Откат   {duration}" : status;
        HelpTips.Set(NavigationHint,status);
        if (layoutPage!="Home") return;
        HomeTime.Text=duration;
        HomeBufferStatus.Text=status; HelpTips.Set(HomeBufferStatus,status);
        HomeBufferStatus.SetResourceReference(TextBlock.ForegroundProperty, settings.ReplayEnabled && (!receiving||service?.AudioWarning!=null)?"WarnBrush":"SubTextBrush");
        HomeProgress.Fraction=seconds/(double)Math.Max(1,settings.ReplaySeconds);
        HomeScreen.Text=m==null?"Выбор экрана":m.Details.Split(" · ")[0];
        HelpTips.Set(HomeScreen,m?.Details ?? "Открыть настройки записи");
        HomeQuality.Text=m==null?"Запись экрана →":$"{(Rec(m).Height>0?Math.Min(m.Bounds.Height,Rec(m).Height):m.Bounds.Height)}p   ·   {Rec(m).Fps} кадр/с";
        HomeSave.IsEnabled=available && !recBusy && !savingReplay;
        HomeSaveTitle.Text=savingReplay?"Сохранение…":"Сохранить откат";
        HomeRecordTitle.Text=AnyRecording?"Остановить":"Запись";
        HomeRecord.IsEnabled=!recBusy;
        HelpTips.Set(HomeRecord,recordKey); HelpTips.Set(HomeShot,"Скриншот · "+shotKey);
        HomeShot.IsEnabled=!shotBusy;
        HomeReplayKey.Text=replayKey;
    }

    private void OpenSearch(object sender, RoutedEventArgs e)
    {
        if (actionSearch!=null) { actionSearch.Activate(); return; }
        var entries=new List<(string Label, string Match, Action Run)>();
        void Add(string name,string match,Action action)=>entries.Add((name,match+" "+name,action));
        Add("Обзор","главная",ShowOverview);
        foreach (var item in NavigationLayout.Normalize(settings.Navigation))
            Add(item.Name,NavigationLayout.Catalog.First(x=>x.Id==item.Id).Name,()=>GoTo(item.Id));
        Add("Сохранить откат   ·   "+replayKey,"повтор видео",()=>_ = SaveReplay());
        Add("Настроить автозажим","автобег кнопки спринт",()=>{GoTo("AutoClicker");if(!AutoClickerState.Running)SetAutoClickerOptions(AutoClickerOptions with{HoldEnabled=true});});
        Add("Громкость программ","микшер",()=>HomeMixer_Click(this,e));
        Add("Горячие клавиши","сочетания",()=>OpenHotkeysWindow(this));
        Add("Настроить меню","навигация скрытые разделы",EditNavigation);
        var query=new TextBox{Height=40,FontSize=16,VerticalContentAlignment=VerticalAlignment.Center,Padding=new Thickness(10,4,10,4)};
        AutomationProperties.SetName(query,"Найти действие");
        var list=new ListBox {BorderThickness=new Thickness(0),Margin=new Thickness(0,12,0,0),FontSize=15};
        list.SetResourceReference(BackgroundProperty,"CardBrush"); list.SetResourceReference(ForegroundProperty,"TextBrush");
        var panel=new DockPanel{Margin=new Thickness(20)}; DockPanel.SetDock(query,Dock.Top);
        panel.Children.Add(query);panel.Children.Add(list);
        var window=new Window {Owner=this,ShowInTaskbar=false,WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Width=520,Height=440,MinWidth=380,MinHeight=240,Title="Найти действие",Content=panel};
        window.SetResourceReference(BackgroundProperty,"CardBrush");window.SetResourceReference(ForegroundProperty,"TextBrush");
        void Filter()
        {
            list.Items.Clear();
            foreach(var command in entries.Where(c=>c.Match.Contains(query.Text.Trim(),StringComparison.OrdinalIgnoreCase)))
                list.Items.Add(new ListBoxItem{Content=command.Label,Tag=command.Run,Padding=new Thickness(12,9,12,9)});
            if(list.Items.Count==0) list.Items.Add(new ListBoxItem{Content="Ничего не найдено",IsEnabled=false});
            else list.SelectedIndex=0;
        }
        void Execute()
        {
            if (list.SelectedItem is not ListBoxItem {Tag:Action run}) return;
            window.Close();
            Dispatcher.BeginInvoke(run);
        }
        query.TextChanged+=(_,_)=>Filter();
        list.PreviewMouseLeftButtonUp+=(_,args)=>{if(ItemsControl.ContainerFromElement(list,args.OriginalSource as DependencyObject) is ListBoxItem) Execute();};
        window.PreviewKeyDown+=(_,args)=>{
            if(args.Key==Key.Escape)window.Close();
            else if(args.Key==Key.Enter)Execute();
            else if(args.Key==Key.Up||args.Key==Key.Down)
            {
                list.SelectedIndex=Math.Clamp(list.SelectedIndex+(args.Key==Key.Up?-1:1),0,list.Items.Count-1);
                list.ScrollIntoView(list.SelectedItem);
            }
            else return;
            args.Handled=true;
        };
        Filter();window.Loaded+=(_,_)=>query.Focus();
        actionSearch=window;
        try { window.ShowDialog(); } finally {actionSearch=null;}
    }
}
