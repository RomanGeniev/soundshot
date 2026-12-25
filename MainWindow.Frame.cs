using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Input;

namespace GraphiteCompanion;

public partial class MainWindow
{
    private void InitFrame()
    {
        var area=SystemParameters.WorkArea;
        MinHeight=Math.Min(MinHeight,area.Height);
        MinWidth=Math.Min(MinWidth,area.Width);
        Width=Math.Min(Width,Math.Max(MinWidth,area.Width-32));
        Height=Math.Min(Height,Math.Max(MinHeight,area.Height-24));
        Caption.SizeChanged+=(_,_)=>AdaptHeader(Caption.ActualWidth);
        Stage.SizeChanged+=(_,_)=>{
            // Available space is already DPI-aware. Only large desktops benefit
            // from additional spacing and type size. WPF reflows live controls.
            double room=Math.Min(Stage.ActualWidth/1750,(Stage.ActualHeight-64)/1040);
            double scale=Math.Clamp(Math.Floor(room*8)/8,1,1.5);
            if(Math.Abs(StudioSurface.LayoutTransform.Value.M11-scale)>.001)
                StudioSurface.LayoutTransform=scale==1?Transform.Identity:new ScaleTransform(scale,scale);
        };
        StateChanged+=(_,_)=>UpdateFrame();
        StudioMonitor.SelectionChanged+=(_,_)=>RefreshStudioBuffer();
        UpdateFrame();
    }

    private void AdaptHeader(double width)
    {
        OverviewBack.MaxWidth=width<1040?0:Math.Min(150,Math.Max(0,(width-840)*.5));
        OutputStrip.Width=Math.Clamp(width-325,382,738);
        var strip=(Grid)OutputStrip.Child;
        strip.ColumnDefinitions[2].Width=new GridLength(width<825?241:276);
        OutputChoice.ColumnDefinitions[1].Width=width<1010?new GridLength(0):new GridLength(1,GridUnitType.Star);
        SidebarNavigation.ApplyTemplate();
        foreach(var item in SidebarNavigation.Children)
            if(item is RadioButton {Content:StackPanel p}&&p.Children.Count>1&&p.Children[1] is TextBlock label)
            {
                label.FontSize=width<810?10:12;
                if (((RadioButton)item).Tag is "Record" && ((RadioButton)item).ToolTip is "Запись экрана")
                    label.Text=width<850?"Запись":"Запись экрана";
            }
        HomeBack.Width=width<810?37:60;
        HeaderRecord.Visibility=width<1040?Visibility.Collapsed:Visibility.Visible;
        if(FindAction.Content is DockPanel panel)
        {
            bool compact=width<895;
            FindAction.Width=compact?43:300;
            panel.Width=compact?18:264;
            panel.Children[0].Visibility=panel.Children[2].Visibility=compact?Visibility.Collapsed:Visibility.Visible;
            ((FrameworkElement)panel.Children[1]).Margin=new Thickness(0,0,compact?0:10,0);
            FindAction.Margin=new Thickness(compact?0:-64,0,0,0);
            FindAction.ToolTip="Найти действие   Ctrl + K";
        }
    }

    private void UpdateFrame()
    {
        bool full=WindowState==WindowState.Maximized;
        FrameZoom.Content=full?"\uE923":"\uE922";
        var text=full?"Восстановить размер":"Развернуть";
        FrameZoom.ToolTip=text;
        AutomationProperties.SetName(FrameZoom,text);
        // Keep the content clear of the invisible resize frame on a maximized HWND.
        var border=SystemParameters.WindowResizeBorderThickness;
        StageInset.Padding=full?new Thickness(border.Left,border.Top,border.Right,border.Bottom):default;
    }

    private void FrameMinimize(object sender,RoutedEventArgs e)=>SystemCommands.MinimizeWindow(this);
    private void FrameToggle(object sender,RoutedEventArgs e)
    {
        if(WindowState==WindowState.Maximized)SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void FrameClose(object sender,RoutedEventArgs e)=>Close();
}
