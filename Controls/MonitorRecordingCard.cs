using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace GraphiteCompanion.Controls;

public sealed class MonitorRecordingCard : Border
{
    public sealed record Choice(int Value, string Label);
    public event Action? Selected;
    private readonly StackPanel parameters=new();
    private readonly Button select=new();
    private readonly TextBlock check=new(){FontSize=12,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center};
    private readonly Expander advanced=new(){Header="Параметры видео"};
    private bool? chosen;
    private bool wasRecording;
    private Expander? commands;
    public void Highlight(bool current)
    {
        if(chosen==current)return;chosen=current;
        check.Text=current?"✓  Выбран":"Выбрать";
        check.SetResourceReference(TextBlock.ForegroundProperty,current?"AccentBrush":"SubTextBrush");
        SetResourceReference(BorderBrushProperty,current?"AccentBrush":"CardBorderBrush");
        SetResourceReference(BackgroundProperty,current?"StudioCaptureBrush":"CardBrush");
        advanced.IsExpanded=current;
    }
    private readonly StackPanel root = new();
    private readonly Button repeat, save, record, shot;
    private readonly TextBlock status;
    private readonly TextBlock duration=new(){FontWeight=FontWeights.SemiBold,FontSize=31};
    private readonly ProgressBar progress=new(){Minimum=0,Maximum=1,Height=5,Margin=new Thickness(0,10,0,3)};
    public event Action? RepeatRequested, SaveRequested, RecordRequested, ScreenshotRequested;
    public List<ComboBox> QualityControls { get; } = new();

    public MonitorRecordingCard(string title, string details)
    {
        CornerRadius = new CornerRadius(19); Padding = new Thickness(18); Margin = new Thickness(0, 0, 0, 4); MinWidth = 0;
        BorderThickness = new Thickness(1); SetResourceReference(BackgroundProperty, "CardBrush"); SetResourceReference(BorderBrushProperty, "CardBorderBrush"); Child = root;
        var heading=new DockPanel();
        duration.SetResourceReference(TextBlock.ForegroundProperty,"AccentBrush");
        DockPanel.SetDock(duration,Dock.Right);heading.Children.Add(duration);
        heading.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis });
        select.Content=heading;select.HorizontalContentAlignment=HorizontalAlignment.Stretch;
        select.SetResourceReference(StyleProperty,"OverlayAction");
        select.Background=System.Windows.Media.Brushes.Transparent;
        select.Click+=(_,_)=>Selected?.Invoke();
        AutomationProperties.SetName(select,"Выбрать для действий · "+title);
        select.ToolTip="Выбрать этот экран для отката, записи и снимка";
        heading.Children.Insert(1,check);DockPanel.SetDock(check,Dock.Right);
        duration.Margin=new Thickness(10,0,0,0);
        root.Children.Add(select);
        var subtitle = new TextBlock { Text = details, FontSize = 11, TextWrapping = TextWrapping.Wrap, MinHeight = 20, Margin = new Thickness(0, 4, 0, 6) };
        subtitle.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush"); root.Children.Add(subtitle);
        AutomationProperties.SetName(this, title);
        repeat = ActionButton("Включить повторы", "GhostButton", () => RepeatRequested?.Invoke());
        save = ActionButton("Сохранить откат", "AccentButton", () => SaveRequested?.Invoke());
        record = ActionButton("Начать запись", "GhostButton", () => RecordRequested?.Invoke());
        shot = ActionButton("Скриншот", "GhostButton", () => ScreenshotRequested?.Invoke());
        status = new TextBlock { FontSize = 12, MinHeight = 18, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        status.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
        HelpTips.Set(repeat, "Накапливает последние минуты только этого монитора. Длительность задаётся над карточками. Остановка повторов не останавливает обычную запись.");
        HelpTips.Set(save, "Сохраняет накопленный повтор только этого монитора. Пока буфер ещё пуст, кнопка недоступна.");
        HelpTips.Set(record, "Начинает или останавливает обычную запись только этого монитора. Остальные мониторы продолжают работать независимо.");
        HelpTips.Set(shot, "Сохраняет снимок только этого монитора.");
    }
    private static Button ActionButton(string text, string style, Action action)
    {
        var b = new Button { Content = text, FontSize = 12, Padding = new Thickness(8, 7, 8, 7) };
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding());
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap); label.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Center);
        b.ContentTemplate = new DataTemplate { VisualTree = label };
        b.SetResourceReference(StyleProperty, style); b.Click += (_, _) => action(); return b;
    }
    public void AddQuality(string label, IEnumerable<Choice> options, int selected, string help, Action<int> changed)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) }); row.ColumnDefinitions.Add(new ColumnDefinition());
        var caption = new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }; row.Children.Add(caption);
        var list = options.ToList(); var combo = new ComboBox { ItemsSource = list, DisplayMemberPath = "Label", FontSize = 12 };
        combo.SelectedItem = list.FirstOrDefault(o => o.Value == selected) ?? list[0];
        combo.SelectionChanged += (_, _) => { if (combo.SelectedItem is Choice choice) changed(choice.Value); };
        AutomationProperties.SetName(combo, AutomationProperties.GetName(this) + ": " + label); HelpTips.Set(combo, help);
        Grid.SetColumn(combo, 1); row.Children.Add(combo); parameters.Children.Add(row); QualityControls.Add(combo);
    }
    public void Complete()
    {
        var repeatArea = new DockPanel();
        DockPanel.SetDock(repeat,Dock.Right);repeat.Margin=new Thickness(5,0,0,0);
        repeatArea.Children.Add(repeat);status.FontSize=11;status.VerticalAlignment=VerticalAlignment.Center;
        repeatArea.Children.Add(status);root.Children.Add(repeatArea);
        progress.SetResourceReference(Control.ForegroundProperty,"AccentBrush");
        AutomationProperties.SetName(progress,"Заполнение буфера "+AutomationProperties.GetName(this));
        root.Children.Add(progress);
        parameters.Margin=new Thickness(0,10,0,0);
        advanced.Content=parameters;advanced.Margin=new Thickness(0,7,0,0);
        advanced.SetResourceReference(Control.ForegroundProperty,"SubTextBrush");
        root.Children.Add(advanced);
        var actions = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        AutomationProperties.SetName(actions,"Запись и снимок");
        actions.ColumnDefinitions.Add(new ColumnDefinition()); actions.ColumnDefinitions.Add(new ColumnDefinition());
        record.Margin = new Thickness(0, 0, 3, 0); shot.Margin = new Thickness(3, 0, 0, 0); Grid.SetColumn(shot, 1);
        actions.Children.Add(record); actions.Children.Add(shot);
        var secondary=new StackPanel();secondary.Children.Add(actions);secondary.Children.Add(save);
        var menu=new Expander{Header="Действия с этим экраном",Content=secondary};
        menu.SetResourceReference(Control.ForegroundProperty,"SubTextBrush");
        commands=menu;
        parameters.Children.Add(menu);
        // Keep per-display commands reachable when the common controls are hidden.
        save.Margin=new Thickness(0,6,0,0);
    }
    public void Update(bool repeating, bool receiving, int seconds, bool canSave, bool recording, bool recovering, bool busy, bool screenshotBusy, TimeSpan? elapsed = null, int limit = 0, string? warning = null)
    {
        duration.Text=repeating||canSave?$"{seconds/60:00}:{seconds%60:00}":"Выкл.";
        duration.FontSize=14;
        duration.VerticalAlignment=VerticalAlignment.Center;
        duration.SetResourceReference(TextBlock.ForegroundProperty,repeating||canSave?"AccentBrush":"SubTextBrush");
        progress.Value=limit>0&&(repeating||canSave)?Math.Clamp(seconds/(double)limit,0,1):0;

        repeat.Content = repeating ? "Выключить" : "Включить";
        AutomationProperties.SetName(repeat,(repeating?"Остановить повторы · ":"Включить повторы · ")+AutomationProperties.GetName(this));
        string media = $"{seconds/60:00}:{seconds%60:00}" + (limit > 0 ? $" / {limit/60:00}:{limit%60:00}" : "");
        status.Text = !repeating ? "Повторы выключены" : receiving ? "Повторы включены" :
            canSave ? $"Восстановление · доступно {seconds/60:00}:{seconds%60:00}" : "Ожидание кадров…";
        status.ToolTip=media;
        if (warning != null) status.Text += " · " + warning;
        status.SetResourceReference(TextBlock.ForegroundProperty, repeating && (!receiving || warning != null) ? "WarnBrush" : "SubTextBrush");
        if(recording&&!wasRecording)advanced.IsExpanded=true;
        if(recording&&!wasRecording&&commands!=null)commands.IsExpanded=true;
        wasRecording=recording;
        record.Content = recording ? "Остановить" : "Начать запись";
        if (recording)
        {
            var time = elapsed ?? TimeSpan.Zero;
            status.Text += recovering ? " · восстановление записи" : $" · запись {(int)time.TotalMinutes}:{time.Seconds:00}";
        }
        repeat.IsEnabled = !busy; save.IsEnabled = canSave && !busy; record.IsEnabled = !busy; shot.IsEnabled = !screenshotBusy;
    }
}
