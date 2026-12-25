using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GraphiteCompanion.Services;

namespace GraphiteCompanion.Controls
{
    /// <summary>The main page and overlay edit the same saved settings and the same worker.</summary>
    public sealed partial class AutoClickerPanel : UserControl
    {
        private readonly MainWindow main;
        private readonly bool compact;
        private readonly TextBox interval = NumberBox(), count = NumberBox(), delay = NumberBox(), x = NumberBox(), y = NumberBox();
        private readonly ComboBox button = Choice("Левая", "Правая", "Средняя");
        private readonly ComboBox clickType = Choice("Одиночный", "Двойной");
        private readonly ComboBox repeat = Choice("До остановки", "Число повторов");
        private readonly ComboBox mode = Choice("Нажатие — вкл. / выкл.", "Пока держу клавишу"), timeLimit = Choice("Без ограничения", "Остановить через");
        private readonly TextBox duration = NumberBox();
        private readonly CheckBox indicator = new() { Content = "Индикатор вне оверлея", Margin = new Thickness(0, 4, 0, 0) };
        private readonly ComboBox position = Choice("За курсором", "В заданной точке");
        private readonly Button start = ActionButton("Запустить", true), key = ActionButton("F6"), pick = ActionButton("Запомнить точку через 3 с");
        private readonly TextBlock status = Text("Готов к запуску", 18), detail = Text("", 12, true), error = Text("", 12), speed = Text("", 11, true), pointSummary = Text("", 12, true);
        private readonly StackPanel editable = new();
        private readonly DispatcherTimer pickTimer = new() { Interval = TimeSpan.FromSeconds(1) };
        private AutoClickerSettings? shown;
        private bool syncing, recording, subscribed;
        private int pickSeconds;
        public event Action? SettingsRequested;
        public System.Collections.Generic.List<ViewLayoutGroup> LayoutGroups { get; } = new();

        public AutoClickerPanel(MainWindow main, bool compact)
        {
            this.main = main;
            this.compact = compact;
            FontSize = 13;
            SetResourceReference(ForegroundProperty, "TextBrush");
            var root = new StackPanel();
            var selector=Selector();
            if(compact)root.Children.Add(selector);
            if (compact)
            {
                Width = 336;
                status.FontSize = 14;
                var title = Text("Автокликер", 17);
                title.FontWeight = FontWeights.SemiBold;
                title.Margin = new Thickness(0, 0, 0, 8);
                root.Children.Add(title);
                root.Children.Add(status);
                detail.Margin = new Thickness(0, 3, 0, 12);
                root.Children.Add(detail);
            }
            else
            {
                var texts = new StackPanel();
                status.FontWeight = FontWeights.SemiBold;
                detail.Margin = new Thickness(0, 5, 0, 0);
                texts.Children.Add(status); texts.Children.Add(detail);
                start.MinWidth = 150;
                var banner = Pair(texts, start, autoRight: true);
                var strip=new DockPanel{Margin=new Thickness(0,0,0,14)};
                selector.Margin=new Thickness(0,0,16,0);
                selector.VerticalAlignment=VerticalAlignment.Center;
                strip.Children.Add(selector);
                var command=Box(banner);command.Margin=default;command.Padding=new Thickness(17,10,12,10);
                strip.Children.Add(command);
                root.Children.Add(strip);
                strip.SizeChanged+=(_,_)=>selector.Width=strip.ActualWidth<910?231:327;
                start.SetResourceReference(StyleProperty,"OverlayAction");
                start.SetResourceReference(BackgroundProperty,"AccentBrush");
                start.SetResourceReference(ForegroundProperty,"AccentSolidTextBrush");
                start.FontWeight=FontWeights.SemiBold;start.MinHeight=41;
            }

            var intervalField = Field("Свой интервал", WithUnit(interval, "мс"));
            HelpTips.Set(interval, "От 10 до 3 600 000 мс. 100 мс = 10 повторов в секунду. В двойном режиме один повтор — два клика.");
            speed.Margin = new Thickness(0, -2, 0, 12);
            if (compact) speed.Visibility = Visibility.Collapsed;
            var clicks = new StackPanel();
            clicks.Children.Add(compact ? intervalField : Pair(intervalField, Field("Задержка старта", WithUnit(delay, "мс")))); clicks.Children.Add(speed);
            clicks.Children.Add(Pair(Field("Кнопка мыши", button), Field("Тип клика", clickType)));
            var repeats = new StackPanel();
            repeats.Children.Add(Pair(Field("Повторять", repeat), Field("Количество", count)));
            repeats.Children.Add(Pair(Field("По времени", timeLimit), Field("Секунды", duration)));
            HelpTips.Set(duration, "От 1 до 86 400 секунд. Отсчёт после задержки старта; пауза над SoundShot тоже учитывается. Остановка по первому достигнутому ограничению.");
            HelpTips.Set(count, "От 1 до 1 000 000 повторов. Двойной клик считается одним повтором.");
            if (compact)
            {
                editable.Children.Add(Field("Как запускать", mode));
                editable.Children.Add(clicks);
                editable.Children.Add(repeats);
                pointSummary.Margin = new Thickness(0, 0, 0, 10);
                editable.Children.Add(pointSummary);
            }
            else
            {
                var location = new StackPanel();
                location.Children.Add(Field("Где нажимать", position));
                location.Children.Add(Pair(Field("Координата X", x), Field("Координата Y", y)));
                pick.HorizontalAlignment = HorizontalAlignment.Stretch;
                location.Children.Add(pick);
                HelpTips.Set(pick, "Нажмите и наведите курсор на нужное место. Через 3 секунды его положение запомнится без клика. Поддерживаются все мониторы.");
                var launch = new StackPanel();
                launch.Children.Add(Field("Как запускать", mode));
                HelpTips.Set(delay, "От 0 до 60 000 мс. Задержка даёт время перенести курсор после запуска кнопкой.");
                launch.Children.Add(Field("Запуск / остановка", key));
                var stopHint = Text("Esc — остановить", 12, true);
                stopHint.Margin = new Thickness(0, 0, 0, 2);
                launch.Children.Add(stopHint);
                indicator.SetResourceReference(StyleProperty, "Switch");
                launch.Children.Add(indicator);
                var left = new StackPanel(); left.Children.Add(Box(clicks, "КЛИКИ")); left.Children.Add(Box(launch, "УПРАВЛЕНИЕ"));
                var right = new StackPanel(); right.Children.Add(Box(repeats, "ПОВТОРЫ")); right.Children.Add(Box(location, "ПОЗИЦИЯ"));
                editable.Children.Add(Pair(left, right));
                LayoutGroups.Add(new ViewLayoutGroup("AutoClicker.left", "Слева", left, "Клики", "Управление"));
                LayoutGroups.Add(new ViewLayoutGroup("AutoClicker.right", "Справа", right, "Повторы", "Позиция"));
            }
            clickSurface = editable;
            holdSurface = BuildHold();
            root.Children.Add(holdSurface);
            root.Children.Add(editable);
            if (compact)
            {
                root.Children.Add(Field("Запуск / остановка · нажмите, чтобы изменить", key));
                start.HorizontalAlignment = HorizontalAlignment.Stretch;
                root.Children.Add(start);
                var more = ActionButton("Все настройки →");
                more.Margin = new Thickness(0, 8, 0, 0);
                more.Click += (_, _) => { SettingsRequested?.Invoke(); main.ShowAutoClickerPage(); };
                root.Children.Add(more);
                HelpTips.Set(start, "Повторное нажатие клавиши или Esc останавливает клики. По окнам SoundShot автокликер не нажимает.");
            }
            error.Margin = new Thickness(0, 8, 0, 0);
            error.SetResourceReference(TextBlock.ForegroundProperty, "MutedFgBrush");
            error.Visibility = Visibility.Collapsed;
            root.Children.Add(error);
            if (compact) Compress(root);
            Content = root;
            foreach (var box in new[] { interval, count, delay, x, y, duration }) box.TextChanged += (_, _) => { if (!syncing) Commit(); };
            foreach (var combo in new[] { button, clickType, repeat, position, mode, timeLimit }) combo.SelectionChanged += (_, _) => { if (!syncing) Commit(); };
            indicator.Click += (_, _) => { if (!syncing) Commit(); };
            start.Click += (_, _) => { if (main.AutoClickerState.Running || (main.AutoClickerOptions.HoldEnabled ? CommitHold() : Commit())) main.ToggleAutoClicker(); Refresh(); };
            foreach (var trigger in new[] { key, holdTrigger })
            {
            trigger.Click += (_, _) =>
            {
                if (recording) { EndRecording(); return; }
                if (!main.BeginAutoClickerKeyRecording(this)) { ShowError("Сначала закройте другой редактор горячих клавиш."); return; }
                recording = true;
                trigger.Content = "Нажмите клавишу…";
                trigger.Focus();
                HelpTips.Set(trigger, "Нажмите F-клавишу или сочетание с Ctrl, Alt, Shift. Esc — отмена.");
            };
            trigger.PreviewKeyDown += RecordKey;
            trigger.LostKeyboardFocus += (_, _) => { if (recording) EndRecording(); };
            }
            pick.Click += (_, _) =>
            {
                if (pickSeconds > 0) { CancelPick(); Commit(); return; }
                main.StopAutoClicker();
                pickSeconds = 3; pick.Content = "Наведите курсор · 3 с";
                main.SetAutoClickerEditorValid(this, false);
                pickTimer.Start();
            };
            pickTimer.Tick += (_, _) =>
            {
                if (--pickSeconds > 0) { pick.Content = $"Наведите курсор · {pickSeconds} с"; return; }
                pickTimer.Stop();
                var point = WindowsAutoClickInput.Cursor();
                syncing = true;
                if (point is { } p) { x.Text = p.X.ToString(CultureInfo.InvariantCulture); y.Text = p.Y.ToString(CultureInfo.InvariantCulture); position.SelectedIndex = 1; }
                syncing = false;
                pick.Content = "Запомнить точку через 3 с";
                if (point == null) ShowError("Не удалось определить положение курсора.");
                Commit();
            };
            Loaded += (_, _) => { if (!subscribed) { main.AutoClickerChanged += Refresh; subscribed = true; } shown = null; Refresh(); };
            Unloaded += (_, _) =>
            {
                if (subscribed) { main.AutoClickerChanged -= Refresh; subscribed = false; }
                EndRecording(); CancelPick(); main.SetAutoClickerEditorValid(this, true);
            };
            IsVisibleChanged += (_, _) => { if (!IsVisible) { EndRecording(); CancelPick(); main.SetAutoClickerEditorValid(this, true); shown = null; } else Refresh(); };
            Refresh();
        }

        public CanvasCard[] CreateCanvasCards()
        {
            var result = new[] {
                new CanvasCard("AutoClicker.clicks", "Клики", LayoutGroups[0].Take(0), 1),
                new CanvasCard("AutoClicker.launch", "Управление", LayoutGroups[0].Take(1), 1),
                new CanvasCard("AutoClicker.repeat", "Повторы", LayoutGroups[1].Take(0), 2),
                new CanvasCard("AutoClicker.position", "Позиция", LayoutGroups[1].Take(1), 2)
            };
            string[][] names = { new[] { "Интервал и задержка", "Кнопка и тип клика" }, new[] { "Режим запуска", "Горячая клавиша", "Индикатор" }, new[] { "Количество повторов", "Ограничение времени" }, new[] { "Режим позиции", "Координаты", "Выбор точки" } };
            for (int i = 0; i < result.Length; i++) {
                // The page editor reparents each card out of the original settings panel.
                result[i].Element.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding(nameof(IsEnabled)) { Source = editable });
                var surface=(Border)result[i].Element;
                var shell=(StackPanel)surface.Child;
                var body=(StackPanel)shell.Children[1];
                var heading=(TextBlock)shell.Children[0];
                heading.Text=new[]{"Действие мыши","Запуск и остановка","Ограничения","Точка клика"}[i];
                if(i==0){
                    surface.SetResourceReference(Border.BackgroundProperty,"StudioOutputBrush");
                    shell.Children.Insert(1,MouseOptions());
                }
                if (i == 0) CanvasParts.Join(body, 0, 2);
                if (i == 1) CanvasParts.Join(body, 1, 2);
                result[i].Inside.Add(new ViewLayoutGroup(result[i].Id + ".elements", "Элементы", body, names[i]));
            }
            return result;
        }
        public void MountCanvas(SnapBoard board)
        {
            editable.Children.Clear();
            var root = (StackPanel)Content; var children = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Cast<UIElement>(root.Children)); root.Children.Clear();
            var dock = new DockPanel();
            foreach (var child in children) if (child != editable && child != holdSurface) { DockPanel.SetDock(child, child == error ? Dock.Bottom : Dock.Top); dock.Children.Add(child); }
            var host = new Grid();
            clickSurface = board;
            board.Visibility = main.AutoClickerOptions.HoldEnabled ? Visibility.Collapsed : Visibility.Visible;
            host.Children.Add(board);
            host.Children.Add(holdSurface);
            dock.Children.Add(host); Content = dock;
        }

        private void CancelPick()
        {
            pickTimer.Stop(); pickSeconds = 0; pick.Content = "Запомнить точку через 3 с";
            main.SetAutoClickerEditorValid(this, true);
        }
        private void EndRecording()
        {
            if (!recording && !adding) return;
            adding = recording = false;
            addKey.Content = "+  Добавить";
            main.EndAutoClickerKeyRecording(this); ShowError(null); Refresh();
        }
        private void RecordKey(object sender, KeyEventArgs e)
        {
            if (!recording) return;
            e.Handled = true;
            var pressed = e.Key == Key.System ? e.SystemKey : e.Key;
            if (pressed == Key.Escape) { EndRecording(); return; }
            if (pressed is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed or Key.DeadCharProcessed) return;
            string? message = main.SaveAutoClickerKey(this, (uint)Keyboard.Modifiers, (uint)KeyInterop.VirtualKeyFromKey(pressed));
            if (message != null) { ShowError(message); return; }
            recording = false; ShowError(null); Refresh();
        }

        private bool Commit()
        {
            var current = main.AutoClickerOptions;
            bool valid = Read(interval, 10, 3_600_000, out int ms);
            valid &= Read(count, 1, 1_000_000, out int repeats, repeat.SelectedIndex == 1);
            valid &= Read(duration, 1, 86400, out int seconds, timeLimit.SelectedIndex == 1);
            int wait = current.StartDelayMs, px = current.X, py = current.Y;
            if (!compact)
            {
                valid &= Read(delay, 0, 60_000, out wait);
                valid &= Read(x, -100_000, 100_000, out px, position.SelectedIndex == 1);
                valid &= Read(y, -100_000, 100_000, out py, position.SelectedIndex == 1);
            }
            main.SetAutoClickerEditorValid(this, valid && pickSeconds == 0);
            duration.IsEnabled = timeLimit.SelectedIndex == 1;
            count.IsEnabled = repeat.SelectedIndex == 1;
            x.IsEnabled = y.IsEnabled = position.SelectedIndex == 1;
            if (!valid) { ShowError("Проверьте выделенное значение. Допустимый диапазон указан в подсказке."); return false; }
            ShowError(null);
            var next = current with { HoldToRun = mode.SelectedIndex == 1, TimeLimited = timeLimit.SelectedIndex == 1,
                RunSeconds = timeLimit.SelectedIndex == 1 ? seconds : current.RunSeconds, ShowIndicator = compact ? current.ShowIndicator : indicator.IsChecked == true, IntervalMs = ms, Button = (AutoClickButton)Math.Max(0, button.SelectedIndex), DoubleClick = clickType.SelectedIndex == 1,
                Limited = repeat.SelectedIndex == 1, RepeatCount = repeat.SelectedIndex == 1 ? repeats : current.RepeatCount,
                FixedPosition = compact ? current.FixedPosition : position.SelectedIndex == 1, X = px, Y = py, StartDelayMs = wait };
            shown = next;
            main.SetAutoClickerOptions(next);
            Refresh();
            return true;
        }
        private static bool Read(TextBox box, int min, int max, out int value, bool required = true)
        {
            bool valid = int.TryParse(box.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
            box.SetResourceReference(BorderBrushProperty, valid || !required ? "CardBorderBrush" : "MutedFgBrush");
            return valid || !required;
        }
        private void ShowError(string? message) { error.Text = message ?? ""; error.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible; }

        private void Refresh()
        {
            if (IsLoaded && !IsVisible) return;
            if (recording && !main.IsAutoClickerKeyRecording) recording = false;
            var options = main.AutoClickerOptions;
            if (shown != options)
            {
                syncing = true;
                mode.SelectedIndex = options.HoldToRun ? 1 : 0; timeLimit.SelectedIndex = options.TimeLimited ? 1 : 0;
                duration.Text = options.RunSeconds.ToString(CultureInfo.InvariantCulture); duration.IsEnabled = options.TimeLimited; indicator.IsChecked = options.ShowIndicator;
                interval.Text = options.IntervalMs.ToString(CultureInfo.InvariantCulture); count.Text = options.RepeatCount.ToString(CultureInfo.InvariantCulture);
                delay.Text = options.StartDelayMs.ToString(CultureInfo.InvariantCulture); x.Text = options.X.ToString(CultureInfo.InvariantCulture); y.Text = options.Y.ToString(CultureInfo.InvariantCulture);
                button.SelectedIndex = (int)options.Button; clickType.SelectedIndex = options.DoubleClick ? 1 : 0;
                repeat.SelectedIndex = options.Limited ? 1 : 0; position.SelectedIndex = options.FixedPosition ? 1 : 0;
                count.IsEnabled = options.Limited; x.IsEnabled = y.IsEnabled = options.FixedPosition;
                LoadHold(options);
                shown = options; syncing = false;
                main.SetAutoClickerEditorValid(this, pickSeconds == 0);
                ShowError(null);
            }
            var state = main.AutoClickerState;
            if(!compact){
                start.SetResourceReference(BackgroundProperty,state.Running?"MutedBgBrush":"AccentBrush");
                start.SetResourceReference(ForegroundProperty,state.Running?"MutedFgBrush":"AccentSolidTextBrush");
            }
            double seconds = Math.Max(0, (state.StartsAt - DateTimeOffset.UtcNow).TotalSeconds);
            status.Text = !state.Running ? (state.Completed > 0 ? "Остановлен" : "Готов к запуску") : seconds > 0 ? $"Старт через {Math.Ceiling(seconds):0} с" : state.WaitingForTarget ? (options.FixedPosition ? "Точка находится в окне SoundShot" : "Наведите курсор вне SoundShot") : "Автокликер работает";
            status.SetResourceReference(TextBlock.ForegroundProperty, state.Running ? "AccentBrush" : "TextBrush");
            detail.Text = state.Error ?? (state.Running || state.Completed > 0 ? $"Повторов: {state.Completed:N0}" + (options.Limited ? $" / {options.RepeatCount:N0}" : "") + "  ·  Esc — остановить" : "По окнам SoundShot клики не выполняются");
            if (state.Running && state.RemainingSeconds is double left) detail.Text += $"  ·  ещё {Math.Ceiling(left):0} с";
            detail.Visibility = compact && !state.Running && state.Completed == 0 && state.Error == null ? Visibility.Collapsed : Visibility.Visible;
            if (compact) status.Margin = new Thickness(0, 0, 0, detail.Visibility == Visibility.Collapsed ? 12 : 0);
            if (!recording)
            {
                holdTrigger.Content = key.Content = main.HotkeyLabel("autoclicker");
                HelpTips.Set(key, "Нажмите и задайте клавишу запуска / остановки. По умолчанию F6. Esc отменяет ввод.");
            }
            holdBody.IsEnabled = !state.Running;
            mouseMode.IsEnabled = holdMode.IsEnabled = !state.Running && !editingCanvas;
            editable.IsEnabled = !state.Running;
            key.IsEnabled = !state.Running;
            start.Content = state.Running ? "Остановить" : options.HoldToRun ? "Удерживайте " + main.HotkeyLabel("autoclicker") : "Запустить";
            start.IsEnabled = state.Running || !options.HoldToRun;
            if (options.HoldEnabled)
            {
                string label = HoldKeys.Label(options.HeldKeys);
                var conflict = main.HoldConflict(options.HeldKeys);
                status.Text = !state.Running ? "Автозажим" : state.Holding ? "Зажато · " + label :
                    $"Перейдите в нужное окно · {Math.Ceiling(seconds):0} с";
                detail.Text = conflict ?? state.Error ?? (state.Running ? "Esc — отпустить кнопки" :
                    $"{label}   ·   {main.HotkeyLabel("autoclicker")} — запуск в игре   ·   Esc — стоп");
                if (state.Running && state.RemainingSeconds is double remaining) detail.Text += $"  ·  ещё {Math.Ceiling(remaining):0} с";
                detail.Visibility = Visibility.Visible;
                detail.SetResourceReference(TextBlock.ForegroundProperty, conflict != null || state.Error != null ? "WarnBrush" : "SubTextBrush");
                if (conflict != null && !state.Running) start.IsEnabled = false;
                if (!state.Running && !options.HoldToRun) start.Content = "Зажать через " + Math.Max(3, (int)Math.Ceiling(options.StartDelayMs/1000d)) + " с";
                HelpTips.Set(start,"Переключитесь в нужное окно до конца отсчёта. В игре можно сразу нажать горячую клавишу.");
            }
            else
            {
                detail.SetResourceReference(TextBlock.ForegroundProperty, state.Error != null ? "WarnBrush" : "SubTextBrush");
                HelpTips.Set(start,"Автокликер не нажимает по окнам SoundShot. Esc останавливает клики.");
            }
            AutomationProperties.SetName(start, state.Running ? "Остановить автокликер" : "Запустить автокликер");
            speed.Text = options.IntervalMs < 1000 ? $"{1000d / options.IntervalMs:0.#} повторов в секунду" : $"Один повтор каждые {options.IntervalMs / 1000d:0.###} с";
            pointSummary.Text = options.FixedPosition ? $"Точка: {options.X}, {options.Y}  ·  задержка {options.StartDelayMs / 1000d:0.###} с" : $"За курсором  ·  задержка {options.StartDelayMs / 1000d:0.###} с";
        }

        private static void Compress(DependencyObject root)
        {
            if (root is StackPanel stack && stack.Margin.Bottom == 12) stack.Margin = new Thickness(0, 0, 0, 7);
            if (root is Panel panel) foreach (UIElement child in panel.Children) Compress(child);
        }

        private static TextBlock Text(string text, double size, bool secondary = false)
        {
            var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
            block.SetResourceReference(TextBlock.ForegroundProperty, secondary ? "SubTextBrush" : "TextBrush"); return block;
        }
        private static TextBox NumberBox()
        {
            var box = new TextBox { Height = 34, Padding = new Thickness(10, 5, 10, 5), VerticalContentAlignment = VerticalAlignment.Center };
            box.SetResourceReference(BackgroundProperty, "InsetBrush"); box.SetResourceReference(ForegroundProperty, "TextBrush"); box.SetResourceReference(BorderBrushProperty, "CardBorderBrush"); return box;
        }
        private static ComboBox Choice(params string[] items) => new() { ItemsSource = items, SelectedIndex = 0, Height = 34, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        private static Button ActionButton(string text, bool accent = false)
        {
            var button = new Button { Content = text, MinHeight = 34, Padding = new Thickness(12, 7, 12, 7) };
            button.SetResourceReference(StyleProperty, accent ? "AccentButton" : "GhostButton"); return button;
        }
        private static FrameworkElement Field(string label, FrameworkElement control)
        {
            AutomationProperties.SetName(control, label);
            var stack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            var caption = Text(label, 12, true); caption.Margin = new Thickness(0, 0, 0, 6);
            stack.Children.Add(caption); stack.Children.Add(control); return stack;
        }
        private static Grid Pair(FrameworkElement left, FrameworkElement right, bool autoRight = false)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = autoRight ? GridLength.Auto : new GridLength(1, GridUnitType.Star) });
            // The layout editor can move each field independently. Carry the
            // gutter with the fields when the original grid is reparented.
            if (left is StackPanel && right is StackPanel)
            {
                grid.ColumnDefinitions[1].Width = new GridLength(0);
                left.Margin = new Thickness(left.Margin.Left, left.Margin.Top, 6, left.Margin.Bottom);
                right.Margin = new Thickness(6, right.Margin.Top, right.Margin.Right, right.Margin.Bottom);
            }
            grid.Children.Add(left); Grid.SetColumn(right, 2); grid.Children.Add(right); return grid;
        }
        private static FrameworkElement WithUnit(FrameworkElement editor, string unit) => Pair(editor, Text(unit, 12, true), autoRight: true);
        private FrameworkElement MouseOptions()
        {
            var panel=new DockPanel{Margin=new Thickness(0,0,0,14)};
            var pointer=new Grid{Width=68,Height=88,Margin=new Thickness(0,0,20,0)};
            var frame=new Border{CornerRadius=new CornerRadius(30),BorderThickness=new Thickness(2)};
            frame.SetResourceReference(Border.BorderBrushProperty,"AccentBorderBrush");frame.SetResourceReference(Border.BackgroundProperty,"InsetBrush");pointer.Children.Add(frame);
            var keys=new Button[3];
            for(int i=0;i<3;i++){
                var cap=new Button{Width=i==2?10:21,Height=i==2?23:34,VerticalAlignment=VerticalAlignment.Top,HorizontalAlignment=i==0?HorizontalAlignment.Left:i==1?HorizontalAlignment.Right:HorizontalAlignment.Center,Margin=new Thickness(6,i==2?12:9,6,0),ToolTip=new[]{"Левая","Правая","Средняя"}[i]+" кнопка мыши"};
                int index=i;
                cap.SetResourceReference(StyleProperty,"OverlayAction");cap.Click+=(_,_)=>button.SelectedIndex=index;
                AutomationProperties.SetName(cap,(string)cap.ToolTip);
                keys[i]=cap;pointer.Children.Add(cap);
            }
            void Paint(){
                for(int i=0;i<3;i++)keys[i].SetResourceReference(BackgroundProperty,i==button.SelectedIndex?"AccentBrush":"TrackBrush");
            }
            Paint();button.SelectionChanged+=(_,_)=>Paint();
            panel.Children.Add(pointer);
            var presets=new StackPanel{VerticalAlignment=VerticalAlignment.Center};
            presets.Children.Add(Text("Интервал между кликами",13,true));
            var choices=new WrapPanel{Margin=new Thickness(0,9,0,0)};
            foreach(int ms in new[]{10,50,100,500}){
                var choice=ActionButton(ms+" мс");choice.Margin=new Thickness(0,0,6,4);choice.Padding=new Thickness(10,6,10,6);
                choice.Click+=(_,_)=>interval.Text=ms.ToString(CultureInfo.InvariantCulture);
                void Mark()=>choice.SetResourceReference(ForegroundProperty,interval.Text==ms.ToString(CultureInfo.InvariantCulture)?"AccentBrush":"TextBrush");
                interval.TextChanged+=(_,_)=>Mark();Mark();choices.Children.Add(choice);
            }
            presets.Children.Add(choices);panel.Children.Add(presets);
            return panel;
        }
        private static Border Box(FrameworkElement child, string? title = null)
        {
            var stack = new StackPanel();
            if (title != null) { var heading = Text(title=="УПРАВЛЕНИЕ"?"Запуск и остановка":title, 17); heading.FontWeight = FontWeights.SemiBold; heading.Margin = new Thickness(0, 0, 0, 10); stack.Children.Add(heading); }
            stack.Children.Add(child);
            var border = new Border { Child = stack, CornerRadius = new CornerRadius(19), Padding = new Thickness(19), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 0, 3) };
            border.SetResourceReference(Border.BackgroundProperty, "CardBrush"); border.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush"); return border;
        }
    }
}
