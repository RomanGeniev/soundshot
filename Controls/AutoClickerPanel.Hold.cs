using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using GraphiteCompanion.Services;

namespace GraphiteCompanion.Controls;

public sealed partial class AutoClickerPanel
{
    private readonly RadioButton mouseMode = new() { Content = "Клики мышью" };
    private readonly RadioButton holdMode = new() { Content = "Автозажим" };
    private readonly WrapPanel chips = new();
    private readonly Button addKey = ActionButton("+  Добавить"), holdTrigger = ActionButton("F6");
    private readonly ComboBox holdStart = Choice("По нажатию", "Пока держу клавишу");
    private readonly ComboBox holdLimit = Choice("Вручную", "По таймеру");
    private readonly TextBox holdDelay = NumberBox(), holdSeconds = NumberBox();
    private readonly CheckBox holdIndicator = new() { Content = "Показывать индикатор" };
    private readonly StackPanel holdBody = new();
    private FrameworkElement holdSurface = null!;
    private FrameworkElement clickSurface = null!;
    private bool adding, editingCanvas;
    internal void SetEditing(bool value)
    {
        editingCanvas = value;
        Refresh();
    }
    private int[]? displayedKeys;
    private readonly System.Collections.Generic.Dictionary<int,Button> keycaps = new();
    private UIElement KeyBoard()
    {
        var keyboard = new StackPanel{Margin=new Thickness(0,24,0,26)};
        void Row(params int[] codes)
        {
            var row=new Grid{Margin=new Thickness(0,0,0,5)};
            foreach(int key in codes)
            {
                double weight=key==32?4:key>128?1.6:1;
                row.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(weight,GridUnitType.Star)});
                string label=key switch {0xA0=>"Shift",0xA2=>"Ctrl",0x20=>"Пробел",0x25=>"←",0x26=>"↑",0x27=>"→",0x28=>"↓",_=>((char)key).ToString()};
                var cap=new Button{Content=label,MinHeight=38,FontSize=14,Padding=new Thickness(0),Margin=new Thickness(2,0,2,0),Cursor=Cursors.Hand};
                AutomationProperties.SetName(cap,"Удержание "+label);
                cap.ToolTip="Добавить или убрать "+label;
                cap.Click+=(_,_)=>{
                    EndRecording();
                    var keys=HoldKeys.Normalize(main.AutoClickerOptions.HeldKeys);
                    if(keys.Contains(key))ChangeKeys(keys.Where(k=>k!=key).ToArray());
                    else AppendKey(key);
                };
                keycaps[key]=cap;
                Grid.SetColumn(cap,row.Children.Count);row.Children.Add(cap);
            }
            keyboard.Children.Add(row);
        }
        foreach(string row in new[]{"QWERTYUIOP","ASDFGHJKL"})Row(row.Select(ch=>(int)ch).ToArray());
        Row([0xA0,.."ZXCVBNM".Select(ch=>(int)ch),0x26]);
        Row(0xA2,32,0x25,0x28,0x27);
        return keyboard;
    }


    private FrameworkElement Selector()
    {
        var buttons = new UniformGrid { Columns = 2 };
        foreach (var b in new[] { mouseMode, holdMode })
        {
            b.SetResourceReference(StyleProperty, "Segment");
            buttons.Children.Add(b);
        }
        mouseMode.Checked += (_, _) => SelectMode(false);
        holdMode.Checked += (_, _) => SelectMode(true);
        var bar = new Border { Padding = new Thickness(4), CornerRadius = new CornerRadius(12),
            Margin = new Thickness(0,0,0,12), Child = buttons, HorizontalAlignment = HorizontalAlignment.Left, Width = compact ? 330 : 370 };
        bar.SetResourceReference(Border.BackgroundProperty, "InsetBrush");
        return bar;
    }

    private void SelectMode(bool hold)
    {
        if (syncing || main.AutoClickerOptions.HoldEnabled == hold) return;
        EndRecording();
        CancelPick();
        main.SetAutoClickerOptions(main.AutoClickerOptions with { HoldEnabled = hold });
        shown = null;
        Refresh();
    }

    private FrameworkElement BuildHold()
    {
        var selection = new StackPanel();
        var title = Text("Удерживаемые кнопки", compact ? 14 : 18);
        title.FontWeight = FontWeights.SemiBold;
        selection.Children.Add(title);
        var note = Text("При смене окна кнопки отпустятся автоматически.", 12, true);
        note.Margin = new Thickness(0,4,0,14);
        selection.Children.Add(note);
        selection.Children.Add(chips);
        if(!compact)selection.Children.Add(KeyBoard());
        var quick = new WrapPanel { Margin = new Thickness(0,6,0,0) };
        void Quick(string text, Action run)
        {
            var b = ActionButton(text);
            b.Margin = new Thickness(0,0,6,6);
            b.Click += (_, _) => run();
            quick.Children.Add(b);
        }
        Quick("Автобег · W", () => ChangeKeys([0x57]));
        Quick("Спринт · Shift + W", () => ChangeKeys([0xa0, 0x57]));
        var mouse = ActionButton("Кнопки мыши  ⌄");
        mouse.Margin = new Thickness(0,0,0,6);
        mouse.ContextMenu = new ContextMenu { PlacementTarget = mouse, Placement = PlacementMode.Bottom };
        foreach (int k in new[] { 1, 2, 4, 5, 6 })
        {
            var item = new MenuItem { Header = HoldKeys.Name(k) };
            item.Click += (_, _) => AppendKey(k);
            mouse.ContextMenu.Items.Add(item);
        }
        mouse.Click += (_, _) => mouse.ContextMenu.IsOpen = true;
        quick.Children.Add(mouse);
        selection.Children.Add(quick);
        addKey.Click += (_, _) =>
        {
            if (adding) { EndRecording(); return; }
            if (!main.BeginAutoClickerKeyRecording(this)) { ShowError("Завершите настройку горячей клавиши."); return; }
            adding = true;
            addKey.Content = "Нажмите клавишу…";
            addKey.Focus();
        };
        addKey.LostKeyboardFocus += (_, _) => { if (adding) EndRecording(); };
        addKey.PreviewKeyDown += (_, e) =>
        {
            if (!adding) return;
            e.Handled = true;
            if (e.IsRepeat) return;
            var k = e.Key == Key.System ? e.SystemKey : e.Key;
            if (k == Key.Escape) { EndRecording(); return; }
            int vk = KeyInterop.VirtualKeyFromKey(k);
            if (!HoldKeys.Allowed(vk)) { ShowError("Выберите букву, цифру, Shift, Ctrl, пробел или стрелку. Esc отменяет ввод."); return; }
            EndRecording();
            AppendKey(vk);
        };
        HelpTips.Set(addKey, "Нажмите одну клавишу. Для сочетания добавляйте их по очереди, до восьми кнопок.");
        if(compact)holdBody.Children.Add(selection);
        else {
            var keyboardCard=Box(selection);keyboardCard.SetResourceReference(Border.BackgroundProperty,"StudioOutputBrush");
            keyboardCard.Padding=new Thickness(22);
            holdBody.Children.Add(keyboardCard);
        }
        var controls = new StackPanel();
        if (!compact)
        {
            controls.Children.Add(Field("Горячая клавиша",holdTrigger));controls.Children.Add(Field("Режим",holdStart));
            controls.Children.Add(Pair(Field("Задержка по клавише", WithUnit(holdDelay, "мс")),
                Field("Остановить", holdLimit)));
            var timeField=Field("Длительность по таймеру", WithUnit(holdSeconds, "с"));
            timeField.Visibility=Visibility.Collapsed;
            holdLimit.SelectionChanged+=(_,_)=>timeField.Visibility=holdLimit.SelectedIndex==1?Visibility.Visible:Visibility.Collapsed;
            controls.Children.Add(timeField);
            holdIndicator.SetResourceReference(StyleProperty,"Switch");
            controls.Children.Add(holdIndicator);
            var stopHint=Text("Esc   ·   Отпустить все кнопки",12,true);stopHint.Margin=new Thickness(0,24,0,0);controls.Children.Add(stopHint);
            holdIndicator.Click += (_, _) => { if (!syncing) CommitHold(); };
            HelpTips.Set(holdDelay,"От 0 до 60 000 мс. Кнопка запуска из окна SoundShot даёт минимум 3 секунды на переход в игру.");
            holdDelay.TextChanged += (_, _) => { if (!syncing) CommitHold(); };
            holdBody.Children.Add(Box(controls, "УПРАВЛЕНИЕ"));
        }
        else
        {
            controls.Children.Add(Field("Запуск", holdStart));
            controls.Children.Add(Pair(Field("Остановить", holdLimit), Field("Секунды", holdSeconds)));
            holdBody.Children.Add(controls);
        }
        holdStart.SelectionChanged += (_, _) => { if (!syncing) CommitHold(); };
        holdLimit.SelectionChanged += (_, _) => { if (!syncing) CommitHold(); };
        holdSeconds.TextChanged += (_, _) => { if (!syncing) CommitHold(); };
        if (compact) return holdBody;
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46, GridUnitType.Star) });
        var left = holdBody.Children[0];
        var right = holdBody.Children[1];
        holdBody.Children.Clear();
        columns.Children.Add(left);
        Grid.SetColumn(right, 2);
        columns.Children.Add(right);
        columns.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        columns.RowDefinitions.Add(new RowDefinition{Height=GridLength.Auto});
        columns.SizeChanged+=(_,e)=>{
            bool narrow=e.NewSize.Width<840;
            columns.ColumnDefinitions[1].Width=new GridLength(narrow?0:14);
            columns.ColumnDefinitions[2].Width=narrow?new GridLength(0):new GridLength(46,GridUnitType.Star);
            Grid.SetRow(right,narrow?1:0);Grid.SetColumn(right,narrow?0:2);
            if(right is FrameworkElement item)item.Margin=new Thickness(0,narrow?12:0,0,0);
        };
        holdBody.Children.Add(columns);
        return new ScrollViewer { Content = holdBody, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }
    private void AppendKey(int k)
    {
        var keys = HoldKeys.Normalize(main.AutoClickerOptions.HeldKeys);
        if (keys.Contains(k)) { ShowError("Эта кнопка уже добавлена."); return; }
        if (keys.Length >= HoldKeys.Limit) { ShowError("Можно удерживать до восьми кнопок."); return; }
        ChangeKeys([.. keys, k]);
    }
    private void ChangeKeys(int[] keys)
    {
        if (!CommitHold()) return;
        main.SetAutoClickerOptions(main.AutoClickerOptions with { HeldKeys = HoldKeys.Normalize(keys) });
        Refresh();
    }
    private bool CommitHold()
    {
        var current = main.AutoClickerOptions;
        int ms = current.StartDelayMs;
        bool valid = compact || Read(holdDelay, 0, 60000, out ms);
        bool timed = holdLimit.SelectedIndex == 1;
        holdSeconds.IsEnabled = timed;
        holdSeconds.Opacity = timed ? 1 : .55;
        valid &= Read(holdSeconds, 1, 86400, out int limit, timed);
        main.SetAutoClickerEditorValid(this, valid);
        if (!valid) { ShowError("Задержка — от 0 до 60 000 мс. Таймер — от 1 до 86 400 секунд."); return false; }
        ShowError(null);
        var next = current with { HoldToRun = holdStart.SelectedIndex == 1, StartDelayMs = ms, TimeLimited = timed,
            RunSeconds = timed ? limit : current.RunSeconds, ShowIndicator = compact ? current.ShowIndicator : holdIndicator.IsChecked == true };
        shown = next;
        main.SetAutoClickerOptions(next);
        Refresh();
        return true;
    }
    private void LoadHold(AutoClickerSettings options)
    {
        bool hold = options.HoldEnabled;
        mouseMode.IsChecked = !hold;
        holdMode.IsChecked = hold;
        holdSurface.Visibility = hold ? Visibility.Visible : Visibility.Collapsed;
        clickSurface.Visibility = hold ? Visibility.Collapsed : Visibility.Visible;
        if (!hold) return;
        holdStart.SelectedIndex = options.HoldToRun ? 1 : 0;
        holdLimit.SelectedIndex = options.TimeLimited ? 1 : 0;
        holdSeconds.Text = options.RunSeconds.ToString();
        holdSeconds.IsEnabled = options.TimeLimited;
        holdSeconds.Opacity = options.TimeLimited ? 1 : .55;
        holdDelay.Text = options.StartDelayMs.ToString();
        holdIndicator.IsChecked = options.ShowIndicator;
        var keys = HoldKeys.Normalize(options.HeldKeys);
        if (displayedKeys?.SequenceEqual(keys) == true) return;
        displayedKeys = keys;
        foreach(var (code,cap) in keycaps)
        {
            var on=keys.Contains(code);
            cap.SetResourceReference(StyleProperty,"OverlayAction");
            cap.SetResourceReference(BackgroundProperty,on?"AccentBrush":"GhostBrush");
            cap.SetResourceReference(ForegroundProperty,on?"AccentSolidTextBrush":"TextBrush");
            cap.IsEnabled=on||keys.Length<HoldKeys.Limit;
            AutomationProperties.SetItemStatus(cap,on?"Выбрана":"Не выбрана");
        }
        chips.Children.Clear();
        foreach (int k in keys)
        {
            var chip = ActionButton(HoldKeys.Name(k) + "   ×");
            chip.FontSize = compact ? 14 : 20;
            chip.FontWeight = FontWeights.SemiBold;
            chip.MinHeight = compact ? 38 : 58;
            chip.MinWidth = compact ? 55 : 82;
            chip.SetResourceReference(ForegroundProperty,"AccentBrush");
            chip.Margin = new Thickness(0,0,8,8);
            chip.Click += (_, _) => ChangeKeys(keys.Where(key => key != k).ToArray());
            HelpTips.Set(chip, "Убрать " + HoldKeys.Name(k));
            AutomationProperties.SetName(chip,"Убрать " + HoldKeys.Name(k));
            chips.Children.Add(chip);
        }
        addKey.MinHeight = compact ? 38 : 58;
        addKey.Margin = new Thickness(0,0,0,8);
        addKey.IsEnabled = keys.Length < HoldKeys.Limit;
        chips.Children.Add(addKey);
    }
}
