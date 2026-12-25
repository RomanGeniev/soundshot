using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GraphiteCompanion.Controls;
using GraphiteCompanion.Services;

namespace GraphiteCompanion;
public partial class MainWindow
{
    private MonitorItem? CurrentScreen=>StudioMonitor.SelectedItem is MonitorItem item&&monitors.Contains(item)?item:null;
    private void RefreshStudioBuffer()
    {
        if(StudioMonitor==null)return;
        var m=CurrentScreen;
        var service=m==null?null:svcs.GetValueOrDefault(m.Device);
        bool has=service?.CanSaveReplay==true,selected=m!=null&&settings.ReplayEnabled&&settings.RecordMonitors?.Contains(m.Device)==true;
        int available=service?.BufferedSeconds??0;
        var status=m==null?"Нет подключённых экранов":!selected?"Повторы выключены":service?.BufferReceivingFrames!=true?
            has?"Восстановление · откат доступен":"Ожидание кадров":available>=settings.ReplaySeconds?"Откат готов":"Накопление";
        StudioBufferStatus.Text=status;StudioBufferStatus.ToolTip=status;
        StudioBufferTime.Text=$"{available/60:00}:{available%60:00}";
        StudioBufferTrack.Fraction=Math.Clamp(available/(double)Math.Max(1,settings.ReplaySeconds),0,1);
        BufferLength.Text=$"Буфер   {StudioBufferTime.Text}   /   {settings.ReplaySeconds/60:00}:{settings.ReplaySeconds%60:00}";
        BufferHotkey.Text=replayKey;
        foreach(var pair in recordingCards)pair.Value.Highlight(pair.Key==m?.Device);
        StudioBufferDisplay.Text=m?.Details??"";StudioBufferDisplay.ToolTip=m?.Details;
        StudioReplay.Content=selected||has?"Сохранить откат":"Включить повторы";
        StudioReplay.IsEnabled=m!=null&&!recBusy&&!startingReplay&&!savingReplay&&(has||!selected);
        StudioRecord.Content=m!=null&&manualCaptures.ContainsKey(m.Device)?"Остановить":"Начать запись";
        StudioRecord.IsEnabled=m!=null&&!recBusy;StudioShot.IsEnabled=m!=null&&!shotBusy;
    }
    private async void QuickReplay(object sender,RoutedEventArgs e)
    {
        if(CurrentScreen is not {} m)return;
        if(svcs.GetValueOrDefault(m.Device)?.CanSaveReplay==true)await SaveReplayFor(m.Device);
        else if(!settings.ReplayEnabled||settings.RecordMonitors?.Contains(m.Device)!=true)await ToggleMonitorReplay(m);
    }
    private async void QuickRecord(object sender,RoutedEventArgs e){if(CurrentScreen is {} m)await ToggleRecordingFor(m.Device);}
    private async void QuickShot(object sender,RoutedEventArgs e){if(CurrentScreen is {} m)await TakeScreenshotFor(m.Device);}

    private void OpenStyles(object sender,RoutedEventArgs e)=>ShowStudio(false,false);
    private void OpenTour(object sender,RoutedEventArgs e)=>ShowStudio(true,false);
    private void ShowStudio(bool tour,bool first)
    {
        if(WelcomeLayer.Child!=null||shutdownStarted)return;
        if(layoutBoards.Values.Any(board=>board.Editing))return;
        var screens=monitors.ToArray();
        var initial=screens.Where(m=>settings.ReplayEnabled&&settings.RecordMonitors?.Contains(m.Device)==true).Select(m=>m.Device).ToHashSet();
        var start=new StudioSetup.Draft(settings.Theme,settings.Accent,StudioPath,StudioOpacity,
            settings.ReplaySeconds,settings.RecordSystemSound,settings.RecordMicrophone,new HashSet<string>(initial));
        var overlayStyle=GetOverlayLayout();
        bool autoImage=!overlayStyle.PlainBackground && string.IsNullOrEmpty(overlayStyle.BackgroundImagePath) && string.IsNullOrEmpty(overlayStyle.BackgroundColor);
        start.MatchOverlay=settings.StudioMatchOverlay!=false &&
            (autoImage?start.Image==DefaultOverlayImage:overlayStyle.BackgroundImagePath==start.Image&&
               (string.IsNullOrEmpty(start.Image)||Math.Abs(overlayStyle.BackgroundImageOpacity-start.Opacity)<.001));
        var setup=new StudioSetup(start,tour,first,settings.StudioIntro==0,
            screens.Select(s=>new StudioSetup.Screen(s.Device,s.Label,s.Details)).ToList(),OverlayKeyText(),replayKey);
        setup.Finish+=(style,record,destination)=>{
            bool selection=!initial.SetEquals(start.Devices);
            bool parameters=start.Duration!=settings.ReplaySeconds||start.SystemAudio!=settings.RecordSystemSound||start.Mic!=settings.RecordMicrophone;
            if(record){
                if((selection||parameters)&&(recBusy||startingReplay||recordClosed||savingReplay||AnyRecording)){
                    setup.Warning("Дождитесь окончания записи или сохранения. Оформление можно применить отдельно.");return;
                }
                if(selection&&(screens.Length!=monitors.Count||screens.Any(s=>!monitors.Any(m=>s.Device==m.Device&&s.DisplayPath==m.DisplayPath)))){
                    setup.Warning("Экраны изменились. Закройте знакомство и откройте его заново.");return;
                }
            }
            if(style&&start.ImageChanged&&start.ImportPath){
                try{start.Image=StudioArt.Import(start.Image);start.ImportPath=false;}
                catch(Exception){setup.Warning("Не удалось сохранить картинку. Выберите другой файл или шаблон.");return;}
            }
            if(record){
                if(selection){
                    foreach(var m in screens){
                        if(start.Devices.Contains(m.Device)){RememberDisplay(m);continue;}
                        if(!initial.Contains(m.Device))continue;
                        replayDisplays.Remove(m.Device);nextReplayAttempt.Remove(m.Device);
                        if(svcs.TryGetValue(m.Device,out var service))service.StopBuffer();
                    }
                    settings.RecordMonitors=screens.Where(m=>start.Devices.Contains(m.Device)).Select(m=>m.Device).ToList();
                    settings.ReplayEnabled=settings.RecordMonitors.Count>0;
                    StudioMonitor.SelectedItem=SelectedMonitors.FirstOrDefault()??monitors.FirstOrDefault();
                }
                if(parameters){
                    settings.ReplaySeconds=start.Duration;BuildDurationCombo();
                    settings.RecordSystemSound=start.SystemAudio;settings.RecordMicrophone=start.Mic;
                    RecSystemSwitch.IsChecked=start.SystemAudio;RecMicSwitch.IsChecked=start.Mic;
                    RefreshRecordingMicrophoneChoices();
                }
                if(selection||parameters){
                    RecSettingsChanged();
                    if(selection&&settings.ReplayEnabled&&!FfmpegInstaller.Installed)_=StartReplayBuffer();
                }
            }
            if(tour)settings.StudioIntro=1;
            WelcomeLayer.Child=null;WelcomeLayer.Visibility=Visibility.Collapsed;
            PageViewport.Visibility=SidebarHost.Visibility=Visibility.Visible;
            BrandHome.Focusable=BrandHome.IsHitTestVisible=HeaderSettings.IsEnabled=HeaderEdit.IsEnabled=FindAction.IsEnabled=HeaderRecord.IsEnabled=true;
            if(style)settings.StudioMatchOverlay=start.MatchOverlay;
            if(style&&start.StyleChanged)ApplyStudioStyle(start);
            ScheduleSave();
            if(destination=="Overlay"){if(overlay?.IsVisible!=true)ToggleOverlay();}
            if(destination=="Record")GoTo("Record");
            if(destination=="Edit"){GoTo("Eq");CustomizeView_Click(this,new RoutedEventArgs());}
            RefreshOverview();
        };
        PageViewport.Visibility=SidebarHost.Visibility=Visibility.Collapsed;
        WelcomeLayer.Child=setup;WelcomeLayer.Visibility=Visibility.Visible;
        BrandHome.Focusable=BrandHome.IsHitTestVisible=HeaderSettings.IsEnabled=HeaderEdit.IsEnabled=FindAction.IsEnabled=HeaderRecord.IsEnabled=false;
        setup.Focus();
    }
    private void ApplyStudioStyle(StudioSetup.Draft choice)
    {
        if(choice.PaletteChanged){
            if(choice.ThemeChanged){settings.Theme=choice.Theme;settings.BackgroundColor=null;}
            settings.Accent=choice.Accent;
            if(ThemeManager.TryCustomColor(choice.Accent,out _))settings.CustomAccent=choice.Accent;
            ApplyTheme();
        }
        RefreshBackdrop();
        if(choice.ImageChanged){
            settings.BackgroundImagePath=choice.Image;settings.BackgroundImageOpacity=choice.Opacity;
            settings.PlainStudioBackground=string.IsNullOrEmpty(choice.Image);RefreshBackdrop();
            (BackgroundImageHost.Content as BackgroundImageSettings)?.Refresh();
            if(choice.MatchOverlay){
                var layout=GetOverlayLayout();layout.BackgroundImagePath=choice.Image;layout.PlainBackground=string.IsNullOrEmpty(choice.Image);
                layout.BackgroundImageOpacity=choice.Opacity;SaveOverlayLayout(layout);
            }
        }
    }
}
