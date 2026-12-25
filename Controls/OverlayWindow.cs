using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using GraphiteCompanion.Audio;
using GraphiteCompanion.Models;
using GraphiteCompanion.Services;
using DrawingPoint = System.Drawing.Point;
using Forms = System.Windows.Forms;

namespace GraphiteCompanion.Controls
{
    /// <summary>
    /// Panel opened by Win+G over desktop-composed games: shows two columns - sound on the left
    /// (mode, equalizer, volume, microphone, output device), recording and per-program volume on the right.
    /// Drag the header to move it; Esc, the hotkey or a click outside closes it.
    /// </summary>
    public sealed partial class OverlayWindow : Window
    {
        private readonly MainWindow main;
        private readonly StackPanel apps = new();
        private readonly Button outputButton = new();
        private readonly Popup outputPopup = new() { StaysOpen = true, AllowsTransparency = true, Placement = PlacementMode.Bottom, PopupAnimation = PopupAnimation.Fade };
        private readonly StackPanel outputItems = new();
        private readonly TextBlock outputError = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 6, 12, 10), Visibility = Visibility.Collapsed };
        private readonly TextBlock replayContext = new() { TextAlignment=TextAlignment.Center, TextTrimming=TextTrimming.CharacterEllipsis, FontSize=12, Margin=new Thickness(0,0,0,3) };
        private readonly Button replayButton = new(), recordButton = new(), shotButton = new(), regionButton = new();
        private readonly TextBlock title = new() { FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly TextBlock subtitle = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly RadioButton[] modes = new RadioButton[3];
        private readonly CheckBox eqSwitch = new() { Content = "Эквалайзер" };
        private readonly Slider volume = new();
        private readonly TextBlock volumeText = new() { Width = 44, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold };
        private readonly ToggleButton mute = new();
        private readonly ToggleButton micButton = new();
        private readonly System.Windows.Shapes.Path micSlash = new()
        {
            Data = Geometry.Parse("M 2,2 L 16,16"), StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Visibility = Visibility.Collapsed,
        };
        private readonly Button compare = new();
        private readonly TextBlock footer = new() { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        private readonly Border dragArea;
        private readonly NowPlayingCard nowPlaying;
        private readonly OverlayTimerCard timerCard;
        private readonly Button timerButton = new();
        private readonly Button clickerButton = new();
        private readonly Popup clickerPopup = new() { StaysOpen = true, AllowsTransparency = true, Placement = PlacementMode.Bottom, PopupAnimation = PopupAnimation.Fade };
        private AutoClickerPanel? clickerPanel;
        private bool? clickerHighlighted;
        private readonly DispatcherTimer clickerLeaveTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(230) };
        private bool clickerLeaveArmed;
        private readonly VoiceQuickCard voiceCard;
        internal bool HasOpenDialog => IsLayoutEditing || OwnedWindows.Cast<Window>().Any(w => w.IsVisible);
        internal bool ActivateOwnedDialog()
        {
            var dialog = OwnedWindows.Cast<Window>().FirstOrDefault(w => w.IsVisible);
            if (dialog == null) return false;
            dialog.Activate();
            return true;
        }
        private IntPtr hwnd;
        private System.Drawing.Rectangle screenBounds;
        private int fullscreenState;
        private DrawingPoint? dragOffset;
        private DrawingPoint lastDragPointer;
        private DrawingPoint pendingDragPointer;
        private bool dragMovePosted, endingDrag;
        private const int DragMoveMessage = 0x8000 + 42;
        internal bool IsDragging => dragOffset != null;
        private bool movedByUser;
        private bool firstPresentationPending;
        private string foregroundAtOpen="";
        private readonly DispatcherTimer displayChange=new(){Interval=TimeSpan.FromMilliseconds(150)};
        private MouseHookProc? mouseHookProc;
        private IntPtr mouseHook;
        private bool loading;
        private readonly WrapPanel customPanel = new();
        private readonly Border customBox = new() { CornerRadius = new CornerRadius(12), Padding = new Thickness(6, 6, 0, 0) };
        private readonly TextBlock customTitle = new() { Text = "МОИ ПРЕСЕТЫ", FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 8) };

        private static T R<T>(string key) => (T)Application.Current.FindResource(key);

        [DllImport("user32.dll", EntryPoint = "SetWindowPos")]
        private static extern bool NativeSetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        private static extern bool GetPhysicalCursorPos(out DrawingPoint point);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int index);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int index, int value);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll", EntryPoint = "GetWindowRect")]
        private static extern bool NativeGetWindowRect(IntPtr hWnd, out NativeRect rect);
        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(DrawingPoint point, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

        // Low-level mouse hooks report physical pixels. Keep every native drag and
        // hit-test operation in that coordinate space, even across mixed-DPI screens.
        private static bool GetWindowRect(IntPtr window, out NativeRect rect)
        {
            IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try { return NativeGetWindowRect(window, out rect); }
            finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
        }
        private static bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags)
        {
            IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try { return NativeSetWindowPos(window, after, x, y, width, height, flags); }
            finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
        }
        private static DrawingPoint Pointer() => GetPhysicalCursorPos(out var point) ? point : Forms.Cursor.Position;
        private static System.Drawing.Rectangle PointerScreen()
        {
            IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
                if (GetMonitorInfo(MonitorFromPoint(Pointer(), 2), ref info))
                    return System.Drawing.Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
                return Forms.Screen.FromPoint(Pointer()).Bounds;
            }
            finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
        }
        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hWnd, int attribute, ref int value, int size);
        [System.Runtime.InteropServices.DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")]
        private static extern bool PostMessageW(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPhysicalPoint(DrawingPoint point);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        private delegate IntPtr MouseHookProc(int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookExW(int id, MouseHookProc proc, IntPtr module, uint thread);
        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr GetModuleHandle(string? name);

        public OverlayWindow(MainWindow main)
        {
            this.main = main;
            clickerLeaveTimer.Tick += (_, _) =>
            {
                clickerLeaveTimer.Stop();
                if (CanDismissForClicker() && clickerLeaveArmed && !PointerInsidePanels(Pointer())) Close();
            };
            HelpTips.Set(eqSwitch, "Включает или отключает эквалайзер выбранного устройства. Настройки полос сохраняются; остальные эффекты управляются отдельно.");
            HelpTips.Set(volume, "Общая громкость выбранного устройства вывода. Изменение применяется сразу и также отражается в Windows.");
            HelpTips.Set(compare, "Удерживайте, чтобы временно услышать звук без эквалайзера и эффектов. Отпустите, чтобы вернуть обработку.");
            HelpTips.Set(replayButton, "Сохранить уже накопленные последние минуты. Длина ролика зависит от настройки и того, сколько времени успел работать буфер.");
            HelpTips.Set(recordButton, "Начать запись с текущего момента или остановить и сохранить начатую запись. Это не сохранение прошлого из буфера.");
            HelpTips.Set(shotButton, "Сохранить один кадр выбранного монитора как PNG в папку записей.");
            WindowStyle = WindowStyle.None;
            AllowsTransparency = false;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;          // never steal the foreground: a fullscreen game stays up
            // Use a normal redirected HWND. A transparent, screen-sized layered window can
            // keep receiving mouse input while its pixels are absent above a fullscreen swap chain.
            SetResourceReference(BackgroundProperty, "CardBrush");
            SizeToContent = SizeToContent.Height;
            UseLayoutRounding = true;
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
            FontSize = 13;
            SetResourceReference(ForegroundProperty, "TextBrush");
            SourceInitialized += (_, _) =>
            {
                hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                // Keep the game active when its pointer is already free.
                if (!interactivePointer) SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000); // WS_EX_NOACTIVATE
                var source = HwndSource.FromHwnd(hwnd);
                source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly;
                source.AddHook(WindowProc);
                int roundCorners = 2;
                DwmSetWindowAttribute(hwnd, 33, ref roundCorners, sizeof(int));
                ApplyNativeOpacityNow();
            };
            SizeChanged += (_, _) => ApplyNativeOpacity();
            IsVisibleChanged += (_, _) => { if(IsVisible)ApplyNativeOpacity(); };
            ContentRendered += (_, _) => { CompleteFirstPresentation(); ApplyNativeOpacity(); if (!movedByUser) PositionOverlay(); LogPresentation("rendered"); };
            displayChange.Tick+=(_,_)=>{displayChange.Stop();RefreshDisplayBounds();};
            Closed+=(_,_)=>displayChange.Stop();

            // ================= header: what is playing now + keyboard / close
            subtitle.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
            var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titles.Children.Add(title);
            titles.Children.Add(subtitle);
            var openApp = new Button
            {
                ToolTip = "Открыть SoundShot", Content = Glyph("\uE8A7", 15),
                Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 4, 0),
                Cursor = Cursors.Hand,
            };
            openApp.SetResourceReference(StyleProperty, "GhostButton");
            System.Windows.Automation.AutomationProperties.SetName(openApp, "Открыть SoundShot");
            openApp.Click += (_, _) => { Close(); main.ShowFromTray(); };
            var keys = new Button { ToolTip = "Изменить горячие клавиши", Content = Glyph("", 15),
                Padding = new Thickness(12, 8, 12, 8), Cursor = Cursors.Hand };
            keys.SetResourceReference(StyleProperty, "GhostButton");
            keys.Click += (_, _) => main.OpenHotkeysWindow(this);
            timerButton.Content = Glyph("\uE916", 15);
            timerButton.Margin = new Thickness(0, 0, 4, 0);
            System.Windows.Automation.AutomationProperties.SetName(timerButton, "Показать или скрыть таймер");
            HelpTips.Set(timerButton, "Показать или скрыть таймер. Скрытие не останавливает отсчёт; выбор сохраняется при закрытии оверлея.");
            timerButton.Click += (_, _) => ToggleLayoutTimer();
            clickerButton.Content = Glyph("\uE962", 15);
            clickerButton.Padding = new Thickness(10, 8, 10, 8);
            clickerButton.Margin = new Thickness(0, 0, 4, 0);
            AutomationPropertiesForClicker();
            clickerPopup.PlacementTarget = clickerButton;
            clickerPopup.VerticalOffset = 8;
            clickerButton.Click += (_, _) =>
            {
                if (clickerPanel == null)
                {
                    clickerPanel = new AutoClickerPanel(main, compact: true);
                    clickerPanel.SettingsRequested += Close;
                    var box = new Border { Child = clickerPanel, Padding = new Thickness(18), CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1) };
                    box.SetResourceReference(Border.BackgroundProperty, "CardBrush");
                    box.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
                    var scroll = new ScrollViewer { Content = box, MaxHeight = Math.Max(240, SystemParameters.WorkArea.Height - 80),
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
                    clickerPopup.Child = scroll;
                }
                clickerPopup.IsOpen = !clickerPopup.IsOpen;
                RefreshClickerButton();
            };
            clickerPopup.Closed += (_, _) => RefreshClickerButton();
            main.AutoClickerChanged += RefreshClickerButton;
            RefreshClickerButton();
            var close = new Button { ToolTip = "Закрыть (Esc)", Content = Glyph("", 15), Padding = new Thickness(12, 8, 12, 8),
                Margin = new Thickness(8, 0, 0, 0), Cursor = Cursors.Hand };
            close.SetResourceReference(StyleProperty, "GhostButton");
            close.Click += (_, _) => Close();
            var headerButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var gallery=new Button{ToolTip="Открыть галерею SoundShot",Content=Glyph("\uE8B9",16)};
            gallery.SetResourceReference(StyleProperty,"GhostButton");
            System.Windows.Automation.AutomationProperties.SetName(gallery,"Галерея");
            gallery.Click+=(_,_)=>{Close();main.OpenStudioGallery();};
            var games=CreateGamesButton();
            var customize = new Button { Content = Labeled("\uE70F","Изменить вид",null,false), ToolTip = "Переставить блоки, изменить размер или вернуть скрытые" };
            customize.SetResourceReference(StyleProperty, "GhostButton");
            System.Windows.Automation.AutomationProperties.SetName(customize, "Изменить вид оверлея");
            customize.Click += (_, _) => EditLayout();
            close.ToolTip="Скрыть оверлей · Esc";
            System.Windows.Automation.AutomationProperties.SetName(close,"Скрыть оверлей");
            System.Windows.Automation.AutomationProperties.SetName(keys,"Горячие клавиши");
            foreach(var b in new[]{timerButton,clickerButton,games,gallery,keys,customize,close}){
                b.Margin=new Thickness(2,0,2,0);b.Padding=new Thickness(11,7,11,7);b.MinHeight=39;
                b.Background=Brushes.Transparent;b.BorderBrush=Brushes.Transparent;b.FontWeight=FontWeights.SemiBold;
                b.SetResourceReference(StyleProperty,"OverlayAction");
                headerButtons.Children.Add(b);
            }
            openApp.Content = new System.Windows.Shapes.Path{
                Data=Geometry.Parse("M 1,9 L 1,14 M 6,5 L 6,18 M 11,1 L 11,22 M 16,6 L 16,17 M 21,3 L 21,20 M 26,8 L 26,15"),
                StrokeThickness=2.6,StrokeStartLineCap=PenLineCap.Round,StrokeEndLineCap=PenLineCap.Round
            };
            ((System.Windows.Shapes.Path)openApp.Content).SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"AccentTextBrush");
            openApp.SetResourceReference(StyleProperty,"AccentButton");
            openApp.Padding=new Thickness(0);openApp.Width=40;openApp.Height=40;openApp.Margin=new Thickness(0,0,12,0);
            titles.Margin=new Thickness(0,0,12,0);
            var header = new DockPanel();
            DockPanel.SetDock(openApp,Dock.Left);header.Children.Add(openApp);
            DockPanel.SetDock(headerButtons,Dock.Right);header.Children.Add(headerButtons);
            var active=new Border{CornerRadius=new CornerRadius(11),Padding=new Thickness(13,10,13,10),Margin=new Thickness(6,0,6,0),VerticalAlignment=VerticalAlignment.Center,Child=Labeled("\uE9E9","Микшер",null,false)};
            active.SetResourceReference(Border.BackgroundProperty,"SelectedBrush");active.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty,"AccentBrush");
            DockPanel.SetDock(active,Dock.Right);header.Children.Add(active);
            header.Children.Add(titles);
            dragArea = new Border
            {
                Child = header, Cursor = Cursors.SizeAll,CornerRadius=new CornerRadius(18),
                Padding = new Thickness(14,11,9,11),Margin=new Thickness(16,14,16,12),
                ToolTip = "Потяните, чтобы переместить оверлей",BorderThickness=new Thickness(1)
            };
            dragArea.SetResourceReference(Border.BackgroundProperty,"MenuBrush");
            dragArea.SetResourceReference(Border.BorderBrushProperty,"CardBorderBrush");
            header.SizeChanged+=(_,_)=>{
                var wide=header.ActualWidth>=855;
                active.Visibility=header.ActualWidth>=860?Visibility.Visible:Visibility.Collapsed;
                customize.Content=wide?Labeled("\uE70F","Изменить вид",null,false):Glyph("\uE70F",15);
                timerButton.Content=wide?Labeled("\uE916","Таймер",null,false):Glyph("\uE916",16);
                clickerButton.Content=wide?Labeled("\uE962","Кликер",null,false):Glyph("\uE962",16);
                gallery.Content=wide?Labeled("\uE8B9","Галерея",null,false):Glyph("\uE8B9",16);
            };
            dragArea.PreviewMouseLeftButtonDown += (_, e) =>
            {
                // Keep the entire toolbar out of the drag surface, including future buttons.
                if (headerButtons.IsMouseOver||openApp.IsMouseOver) return;
                e.Handled = StartDragging(Pointer());
            };
            dragArea.PreviewMouseLeftButtonUp += (_, e) =>
            {
                if (dragOffset == null) return;
                QueueDragMove(Pointer(), released: true);
                e.Handled = true;
            };
            dragArea.PreviewMouseMove += (_, e) =>
            {
                if (dragOffset == null) return;
                // Captured input is the single drag stream, including redirected mouse
                // input. Read the current physical pointer instead of queued coordinates.
                QueueDragMove(Pointer(), released: e.LeftButton != MouseButtonState.Pressed);
                e.Handled = true;
            };
            dragArea.LostMouseCapture += (_, _) =>
            {
                StopDragging();
                clickerLeaveTimer.Stop();
            };

            // ================= left column: sound
            // ---- mode
            var modeGrid = new UniformGrid { Columns = 3 };
            string[] glyphs = { "", "", "" };
            foreach (ListeningMode m in Enum.GetValues<ListeningMode>())
            {
                var mode = m;
                var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
                content.Children.Add(new TextBlock { Text = glyphs[(int)m], FontFamily = R<FontFamily>("IconFont"), FontSize = 16, VerticalAlignment = VerticalAlignment.Center });
                content.Children.Add(new TextBlock { Text = FactoryPresets.Name(m), Margin = new Thickness(8, 0, 0, 0), FontSize = 14 });
                var rb = new RadioButton { GroupName = "OverlayMode", Content = content, Padding = new Thickness(0, 8, 0, 8) };
                rb.SetResourceReference(StyleProperty, "Segment");
                rb.Click += (_, _) => { main.SelectModeFromOutside(mode); Refresh(); };
                modes[(int)m] = rb;
                modeGrid.Children.Add(rb);
            }
            var modeBox = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(4), Child = modeGrid };
            modeBox.SetResourceReference(Border.BackgroundProperty, "InsetBrush");

            // ---- equalizer + compare
            eqSwitch.SetResourceReference(StyleProperty, "Switch");
            eqSwitch.Click += (_, _) => { main.ToggleEqFromOutside(); Refresh(); };
            eqSwitch.VerticalAlignment = VerticalAlignment.Center;
            compare.SetResourceReference(StyleProperty, "GhostButton");
            compare.PreviewMouseLeftButtonDown += (_, _) => { main.CompareOn(); compare.CaptureMouse(); };
            compare.PreviewMouseLeftButtonUp += (_, _) => { compare.ReleaseMouseCapture(); main.CompareOff(); };
            var eqRow = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            eqRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            eqRow.ColumnDefinitions.Add(new ColumnDefinition());
            eqRow.Children.Add(eqSwitch);
            compare.Padding = new Thickness(12, 6, 12, 6);
            compare.Margin = new Thickness(16, 0, 0, 0);
            compare.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetColumn(compare, 1);
            eqRow.Children.Add(compare);

            // ---- volume + microphone
            var volRow = new Grid();
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            volRow.ColumnDefinitions.Add(new ColumnDefinition());
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            volRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            mute.SetResourceReference(StyleProperty, "IconToggle");
            mute.ToolTip = "Выключить / включить звук";
            mute.Content = new TextBlock { FontFamily = R<FontFamily>("IconFont"), FontSize = 15 };
            mute.Click += (_, _) => { main.ToggleMuteFromOutside(); Refresh(); };
            volRow.Children.Add(mute);
            volume.SetResourceReference(StyleProperty, "VolumeSlider");
            volume.Margin = new Thickness(12, 0, 12, 0);
            volume.VerticalAlignment = VerticalAlignment.Center;
            volume.ValueChanged += (_, e) =>
            {
                volumeText.Text = $"{(int)Math.Round(e.NewValue)}%";
                if (!loading) main.SetVolumeFromOutside((int)Math.Round(e.NewValue));
            };
            Grid.SetColumn(volume, 1);
            volRow.Children.Add(volume);
            Grid.SetColumn(volumeText, 2);
            volRow.Children.Add(volumeText);

            micButton.SetResourceReference(StyleProperty, "IconToggle");
            micButton.Margin = new Thickness(12, 0, 0, 0);
            micButton.VerticalAlignment = VerticalAlignment.Center;
            var micIcon = new Grid { Width = 18, Height = 18, IsHitTestVisible = false };
            var micGlyph = Glyph("\uE720", 16);
            micGlyph.HorizontalAlignment = HorizontalAlignment.Center;
            micIcon.Children.Add(micGlyph);
            micSlash.SetBinding(System.Windows.Shapes.Shape.StrokeProperty,
                new System.Windows.Data.Binding("Foreground") { Source = micButton });
            micIcon.Children.Add(micSlash);
            micButton.Content = micIcon;
            System.Windows.Automation.AutomationProperties.SetName(micButton, "Отключить микрофон");
            micButton.Click += (_, _) => { main.ToggleMicMute(fromHotkey: false); Refresh(); };
            Grid.SetColumn(micButton, 3);
            volRow.Children.Add(micButton);

            customTitle.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
            customBox.Child = customPanel;
            customBox.SetResourceReference(Border.BackgroundProperty, "InsetBrush");
            var left = new StackPanel();
            left.Children.Add(Section("ЗВУК", first: true));
            left.Children.Add(modeBox);
            left.Children.Add(customTitle);
            left.Children.Add(customBox);
            left.Children.Add(eqRow);
            left.Children.Add(Section("ГРОМКОСТЬ"));
            left.Children.Add(volRow);
            voiceCard = new VoiceQuickCard(value =>
            {
                main.SetOverlayVoice(value);
                RefreshVoice();
            });
            left.Children.Add(voiceCard);
            left.Children.Add(Section("КУДА ИДЁТ ЗВУК"));
            outputButton.SetResourceReference(StyleProperty, "OverlayAction");
            outputButton.Background=Brushes.Transparent;outputButton.FontSize=19;outputButton.FontWeight=FontWeights.SemiBold;
            outputButton.Padding = new Thickness(14, 10, 14, 10);
            outputButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            outputButton.Click += (_, _) =>
            {
                if (outputPopup.IsOpen) { outputPopup.IsOpen = false; return; }
                outputError.Visibility = Visibility.Collapsed;
                RefreshOutputs();
                ((Border)outputPopup.Child).Width = outputButton.ActualWidth;
                outputPopup.IsOpen = true;
            };
            outputError.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var outputContent = new StackPanel();
            outputContent.Children.Add(outputError);
            outputContent.Children.Add(outputItems);
            var popupBox = new Border { CornerRadius = new CornerRadius(12), Padding = new Thickness(6, 6, 6, 2), BorderThickness = new Thickness(1), Margin = new Thickness(0, 6, 0, 12), Child = outputContent,
                                        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 0, Opacity = 0.5 } };
            popupBox.SetResourceReference(Border.BackgroundProperty, "CardBrush");
            popupBox.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
            outputPopup.Child = popupBox;
            outputPopup.PlacementTarget = outputButton;
            left.Children.Add(outputButton);
            left.Children.Add(outputPopup);
            left.Children.Add(clickerPopup);

            // ================= right column: recording + programs
            var recRow = new UniformGrid { Columns = 4 };
            foreach (var b in new[] { replayButton, recordButton, shotButton, regionButton })
            {
                b.SetResourceReference(StyleProperty,"OverlayAction");
                if(b==replayButton){b.SetResourceReference(BackgroundProperty,"AccentBrush");b.SetResourceReference(ForegroundProperty,"AccentSolidTextBrush");}
                else b.Background=Brushes.Transparent;
                b.Padding = new Thickness(4, 8, 4, 8);
                b.Margin = new Thickness(b == replayButton ? 0 : 3, 0, b == regionButton ? 0 : 3, 0);
                recRow.Children.Add(b);
            }
            replayButton.Click += async (_, _) => { Close(); await main.SaveReplay(); };
            recordButton.Click += async (_, _) => { Close(); await main.ToggleRecording(); };
            regionButton.Click += async (_, _) => { Close(); await main.TakeRegionScreenshot(); };
            HelpTips.Set(regionButton, "Выделить область, сохранить снимок в галерею и скопировать в буфер обмена. Esc — отмена.");
            shotButton.Click += async (_, _) => { Close(); await main.TakeScreenshot(); };

            var appsScroll = new ScrollViewer { Content = apps, MinHeight=178, MaxHeight = 322, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            var right = new StackPanel();
            right.Children.Add(Section("ЗАПИСЬ ЭКРАНА", first: true));
            right.Children.Add(recRow);
            timerCard = new OverlayTimerCard(main.CountdownTimer);
            main.CountdownTimer.Changed += RefreshTimerVisibility;
            RefreshTimerVisibility();
            timerCard.Width = double.NaN;
            timerCard.HorizontalAlignment = HorizontalAlignment.Stretch;
            right.Children.Add(timerCard);
            right.Children.Add(Section("ГРОМКОСТЬ ПРОГРАММ"));
            right.Children.Add(appsScroll);

            // ================= configurable blocks
            nowPlaying = new NowPlayingCard(main);
            layout = main.GetOverlayLayout().Normalize();
            InitializeBlocks(left, right, modeBox, eqRow, volRow, recRow, appsScroll);
            overlayBoard.ModeChanged += () => { openApp.IsEnabled = timerButton.IsEnabled = clickerButton.IsEnabled = keys.IsEnabled = gallery.IsEnabled = games.IsEnabled = customize.IsEnabled = !IsLayoutEditing; };
            footer.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
            var layoutDock = new DockPanel(); layoutContent = layoutDock;
            DockPanel.SetDock(dragArea, Dock.Top); layoutDock.Children.Add(dragArea);
            footer.Margin = new Thickness(30, 0, 30, 12); DockPanel.SetDock(footer, Dock.Bottom); layoutDock.Children.Add(footer);
            DockPanel.SetDock(clickerPopup, Dock.Bottom); layoutDock.Children.Add(clickerPopup);
            overlayBoard.Margin = new Thickness(16, 0, 8, 6); layoutDock.Children.Add(overlayBoard);

            var backdrop = new Grid();backdrop.Children.Add(backgroundPicture);backdrop.Children.Add(layoutContent);
            var panel = new Border
            {
                CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                Child = backdrop,
            };
            panel.SetBinding(Border.BackgroundProperty,new System.Windows.Data.Binding("Background"){Source=this});
            panel.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
            panel.MouseLeftButtonDown += (_, _) => outputPopup.IsOpen = false;
            panel.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty,"TextBrush");
            Content = panel;
            ApplyLayout(layout);
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                if (HasOpenDialog || main.IsAutoClickerKeyRecording) return;
                e.Handled = true;
                DismissFromEscape();
            };
            // The global keyboard hook handles Escape while the game keeps keyboard focus.
            Closed += (_, _) =>
            {
                firstPresentationPending=false;
                clickerLeaveTimer.Stop();
                StopDragging();
                nowPlaying.Dispose();
                timerCard.Dispose();
                main.CountdownTimer.Changed -= RefreshTimerVisibility;
                if (mouseHook != IntPtr.Zero) UnhookWindowsHookEx(mouseHook);
                mouseHook = IntPtr.Zero;
                mouseHookProc = null;
                outputPopup.IsOpen = false;
                clickerPopup.IsOpen = false;
                gamesPopup.IsOpen = false;
                main.AutoClickerChanged -= RefreshClickerButton;
                main.CompareOff();
            };
        }

        private void RefreshVoice() => voiceCard.Update(main.GetOverlayVoice());

        private void AutomationPropertiesForClicker()
        {
            System.Windows.Automation.AutomationProperties.SetName(clickerButton, "Настройки автокликера");
            HelpTips.Set(clickerButton, "Открыть или скрыть быстрые настройки автокликера. В панели можно изменить клавишу запуска и остановки.");
        }
        private void RefreshClickerButton()
        {
            bool running = main.AutoClickerState.Running;
            bool highlighted = running || clickerPopup.IsOpen;
            if (clickerHighlighted != highlighted)
            {
                clickerHighlighted = highlighted;
                clickerButton.SetResourceReference(StyleProperty,"OverlayAction");
                clickerButton.SetResourceReference(BackgroundProperty,highlighted?"SelectedBrush":"MenuBrush");
            }
            System.Windows.Automation.AutomationProperties.SetItemStatus(clickerButton, running ? "Автокликер работает" : "Автокликер остановлен");
            if (!CanDismissForClicker()) { clickerLeaveTimer.Stop(); clickerLeaveArmed = false; return; }
            if (PointerInsidePanels(Pointer())) { clickerLeaveArmed = true; clickerLeaveTimer.Stop(); }
            else if (clickerLeaveArmed && !clickerLeaveTimer.IsEnabled) clickerLeaveTimer.Start();
        }
        private bool CanDismissForClicker() => IsVisible && main.AutoClickerState.Running && dragOffset == null && !HasOpenDialog && !main.IsAutoClickerKeyRecording;
        private bool PointerInsidePanels(DrawingPoint pointer)
        {
            bool Inside(IntPtr window) => window != IntPtr.Zero && GetWindowRect(window, out var bounds) &&
                pointer.X >= bounds.Left && pointer.X < bounds.Right && pointer.Y >= bounds.Top && pointer.Y < bounds.Bottom;
            if (Inside(hwnd)) return true;
            if (Inside(nowPlaying.VolumePopupHandle)) return true;
            if (gamesPopup.IsOpen && PresentationSource.FromVisual(gamesPopup.Child) is HwndSource games && Inside(games.Handle)) return true;
            if (outputPopup.IsOpen && PresentationSource.FromVisual(outputItems) is HwndSource output && Inside(output.Handle)) return true;
            if (clickerPopup.IsOpen && clickerPanel != null)
            {
                if (PresentationSource.FromVisual(clickerPanel) is HwndSource popup && Inside(popup.Handle)) return true;
                // ComboBox dropdowns are separate HWNDs; crossing into them is not leaving the panel.
                IntPtr hit = GetAncestor(WindowFromPhysicalPoint(pointer), 2);
                GetWindowThreadProcessId(hit, out uint process);
                if (process == Environment.ProcessId && hit != new WindowInteropHelper(main).Handle) return true;
            }
            return false;
        }
        internal void DismissFromEscape()
        {
            if (gamesPopup.IsOpen) { gamesPopup.IsOpen = false; return; }
            if (nowPlaying.CloseVolumePopup()) return;
            if (main.AutoClickerState.Running) { main.StopAutoClicker(); return; }
            if (clickerPopup.IsOpen) { clickerPopup.IsOpen = false; return; }
            Close();
        }

        private void RefreshTimerVisibility()
        {
            bool shown = main.CountdownTimer.IsShown && (layout?.Blocks.FirstOrDefault(x => x.Id == "timer")?.Visible ?? true);
            // The outer edit tile owns block visibility. Its content must be
            // measurable immediately when a hidden block is restored in a draft.
            bool preview=IsLayoutEditing&&beforeEditing?.Blocks.Any(b=>b.Id=="timer"&&!b.Visible)==true;
            timerCard.Visibility = main.CountdownTimer.IsShown||preview ? Visibility.Visible : Visibility.Collapsed;
            timerButton.SetResourceReference(StyleProperty,"OverlayAction");
            timerButton.SetResourceReference(BackgroundProperty,shown?"SelectedBrush":"MenuBrush");
            System.Windows.Automation.AutomationProperties.SetItemStatus(timerButton, shown ? "Таймер показан" : "Таймер скрыт");
        }

        private TextBlock Section(string text, bool first = false)
        {
            var t = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 9) };
            t.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            return t;
        }

        private static TextBlock Glyph(string glyph, double size = 14) =>
            new() { Text = glyph, FontFamily = R<FontFamily>("IconFont"), FontSize = size, VerticalAlignment = VerticalAlignment.Center };

        /// <summary>Icon + title, with the hotkey as a small line under it.</summary>
        private StackPanel Labeled(string glyph, string text, string? hotkey, bool vertical)
        {
            var title = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            title.Children.Add(Glyph(glyph));
            title.Children.Add(new TextBlock { Text = text, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            if (hotkey == null) return title;
            var sp = new StackPanel();
            if (vertical)
            {
                // Keep the full button width for the caption, even in a narrow overlay.
                // The icon has its own line so it cannot squeeze words into fragments.
                var icon = Glyph(glyph); icon.HorizontalAlignment = HorizontalAlignment.Center;
                sp.Children.Add(icon);
                sp.Children.Add(new TextBlock { Text = text, Margin = new Thickness(0, 4, 0, 0),
                    TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
            }
            else sp.Children.Add(title);
            var hint = new TextBlock { Text = hotkey, FontSize = 11, Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap, TextAlignment = vertical ? TextAlignment.Center : TextAlignment.Left };
            hint.SetResourceReference(TextBlock.ForegroundProperty, hotkey==main.HotkeyLabel("replay")?"AccentTextBrush":"SubTextBrush");
            sp.Children.Add(hint);
            return sp;
        }

        /// <summary>Shows a non-layered panel on the monitor under the mouse cursor,
        /// without taking the foreground. Clicks still reach the panel
        /// (WM_MOUSEACTIVATE → MA_NOACTIVATE); the global keyboard hook handles Escape.</summary>
        public void Open()
        {
            foregroundAtOpen=OverlayDisplay.ForegroundDescription();
            SHQueryUserNotificationState(out fullscreenState);
            Refresh();
            var foregroundScreen = OverlayDisplay.ForegroundBounds();
            PreparePointer(foregroundScreen);
            screenBounds = foregroundScreen ?? PointerScreen();
            WindowStartupLocation = WindowStartupLocation.Manual;
            // The first HWND may still have its provisional size and background.
            // Keep it invisible until WPF has rendered and positioned the real panel.
            BeginFirstPresentation();
            // Create the HWND on the target monitor before measuring the panel at that monitor's DPI.
            new WindowInteropHelper(this).EnsureHandle();
            SetWindowPos(hwnd, new IntPtr(-1), screenBounds.Left + 16, screenBounds.Top + 16, 200, 200, 0x0010);
            double scale = Math.Max(96, GetDpiForWindow(hwnd)) / 96.0;
            var limits=OverlayDisplay.Limits(screenBounds,scale*96,layout.Width*layout.Scale);
            Width = limits.Width;MaxHeight=limits.Height;
            ApplyNativeOpacity();
            Show();
            AcquirePointer();
            UpdateLayout();
            PositionOverlay();
            // Also handles a reused window after Hide when ContentRendered is not raised again.
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle,new Action(CompleteFirstPresentation));
            mouseHookProc = OnMouseHook;
            mouseHook = SetWindowsHookExW(14 /* WH_MOUSE_LL */, mouseHookProc, GetModuleHandle(null), 0);
            if (mouseHook == IntPtr.Zero)
                SettingsStore.LogError(new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Overlay mouse listener"));
            LogPresentation("opened");
        }

        private void BeginFirstPresentation()
        {
            firstPresentationPending=true;
            Opacity=0;
            ApplyNativeOpacityNow();
        }

        private void CompleteFirstPresentation()
        {
            if(!firstPresentationPending||!IsVisible||hwnd==IntPtr.Zero)return;
            UpdateLayout();
            if(!movedByUser)PositionOverlay();
            firstPresentationPending=false;
            Opacity=1;
            // Restore the user's native alpha after WPF changes layered-window styles.
            ApplyNativeOpacity();
        }

        private bool StartDragging(DrawingPoint pointer)
        {
            if (IsDragging || !IsVisible || !GetWindowRect(hwnd, out var rect)) return false;
            dragOffset = new DrawingPoint(pointer.X - rect.Left, pointer.Y - rect.Top);
            lastDragPointer = pointer;
            pendingDragPointer = pointer;
            endingDrag = false;
            movedByUser = true;
            outputPopup.IsOpen = false;
            nowPlaying.SetPanelMoving(true);
            if (!dragArea.CaptureMouse())
            {
                StopDragging();
                return false;
            }
            return true;
        }

        private void QueueDragMove(DrawingPoint pointer, bool released = false)
        {
            if (dragOffset == null || endingDrag) return;
            pendingDragPointer = pointer;
            endingDrag = released;
            if (dragMovePosted) return;
            // One native message consumes the latest pointer position. Moving the HWND
            // never waits for the next WPF render, even with software rendering.
            dragMovePosted = PostMessageW(hwnd, DragMoveMessage, IntPtr.Zero, IntPtr.Zero);
            if (!dragMovePosted)
            {
                MoveToPointer(pointer);
                if (endingDrag) StopDragging();
            }
        }

        private void MoveToPointer(DrawingPoint pointer)
        {
            if (dragOffset is not { } offset || !IsVisible || pointer == lastDragPointer) return;
            if (SetWindowPos(hwnd, IntPtr.Zero, pointer.X - offset.X, pointer.Y - offset.Y, 0, 0,
                0x0001 | 0x0004 | 0x0010 | 0x0400)) // NOSIZE | NOZORDER | NOACTIVATE | NOSENDCHANGING
                lastDragPointer = pointer;
        }

        private void StopDragging()
        {
            if (dragOffset == null) return;
            dragOffset = null;
            dragMovePosted = endingDrag = false;
            if (dragArea.IsMouseCaptured) dragArea.ReleaseMouseCapture();
            nowPlaying.SetPanelMoving(false);
            RememberLayoutPosition();
        }

        private IntPtr OnMouseHook(int code, IntPtr message, IntPtr data)
        {
            // Synthetic clicks must not dismiss the overlay. Header dragging is
            // handled by captured WPF input, independently of this desktop listener.
            if (code == 0 && (Marshal.ReadInt32(data, 12) & 1) != 0) return CallNextHookEx(mouseHook, code, message, data);
            if (code == 0)
            {
                int kind = message.ToInt32();
                if (kind is 0x0201 or 0x0204 or 0x0207 or 0x020B)
                    OnDesktopPress(new DrawingPoint(Marshal.ReadInt32(data), Marshal.ReadInt32(data, 4)));
            }
            return CallNextHookEx(mouseHook, code, message, data);
        }

        private void OnDesktopPress(DrawingPoint pointer)
        {
            if (!IsVisible || dragOffset != null || HasOpenDialog) return;
            if (GetWindowRect(hwnd, out var bounds) &&
                pointer.X >= bounds.Left && pointer.X < bounds.Right && pointer.Y >= bounds.Top && pointer.Y < bounds.Bottom) return;
            IntPtr hit = GetAncestor(WindowFromPhysicalPoint(pointer), 2 /* GA_ROOT */);
            if (hit == hwnd) return;
            if (hit == nowPlaying.VolumePopupHandle) return;
            if (gamesPopup.IsOpen && PresentationSource.FromVisual(gamesPopup.Child) is HwndSource games && hit == games.Handle) return;
            if (outputPopup.IsOpen && PresentationSource.FromVisual(outputItems) is HwndSource popup && hit == popup.Handle) return;
            if (clickerPopup.IsOpen)
            {
                GetWindowThreadProcessId(hit, out uint process);
                if (process == Environment.ProcessId) return; // includes ComboBox dropdown windows
            }
            // Close after returning from the hook so the input queue is never blocked by teardown.
            Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => { if (IsVisible && dragOffset == null && !HasOpenDialog) Close(); }));
        }

        private void LogPresentation(string stage)
        {
            try
            {
                Directory.CreateDirectory(SettingsStore.Folder);
                File.AppendAllText(Path.Combine(SettingsStore.Folder, "overlay.log"),
                    $"[{DateTime.Now:O}] {stage} shellState={fullscreenState} " +
                    $"exclusiveD3D={fullscreenState == 3} exStyle=0x{GetWindowLong(hwnd, -20):X8} " +
                    $"size={ActualWidth:0}x{ActualHeight:0} opacity={Opacity:0.0} bounds={screenBounds} dpi={GetDpiForWindow(hwnd)} foregroundBefore={foregroundAtOpen} foregroundNow={OverlayDisplay.ForegroundDescription()}\n");
            }
            catch { }
        }

        private IntPtr WindowProc(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if(msg is 0x007e or 0x02e0){displayChange.Stop();displayChange.Start();}
            if(msg==0x0006&&w.ToInt64()!=0)LogPresentation("activated");
            if (msg == DragMoveMessage)
            {
                handled = true;
                dragMovePosted = false;
                if (dragOffset != null)
                {
                    MoveToPointer(pendingDragPointer);
                    if (endingDrag) StopDragging();
                }
                return IntPtr.Zero;
            }
            // HwndTarget normally strips WS_EX_LAYERED from opaque WPF windows.
            // Preserve constant alpha while preparing the first frame or showing user transparency.
            if (msg == 0x007C && w.ToInt64() == -20 && (firstPresentationPending || layout.Opacity < .999) && l != IntPtr.Zero)
            {
                Marshal.WriteInt32(l, 4, Marshal.ReadInt32(l, 4) | 0x00080000);
                handled = true; return IntPtr.Zero;
            }
            if (msg == 0x007D && w.ToInt64() == -20 && !applyingOpacity && (firstPresentationPending || layout.Opacity < .999))
                QueueNativeOpacity(); // WM_STYLECHANGED: reconcile alpha after native/WPF style transactions.
            // Eat the native message before WPF routes it to buttons, sliders or voice presets.
            if ((msg is 0x0201 or 0x0203 or 0x0204 or 0x0206 or 0x0207 or 0x0209 or 0x020A or 0x020B or 0x020D or 0x020E) && BlockPointerPress(msg, l))
            {
                handled = true;
                return IntPtr.Zero;
            }
            if (msg == 0x0021 && !interactivePointer && !IsLayoutEditing) // WM_MOUSEACTIVATE
            {
                handled = true;
                return new IntPtr(3); // MA_NOACTIVATE
            }
            return IntPtr.Zero;
        }

        private void PositionOverlay()
        {
            if (IsDragging || !IsVisible || hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var rect)) return;
            int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
            double x = layout.RememberPosition ? layout.X ?? .5 : .5, y = layout.RememberPosition ? layout.Y ?? .5 : .5;
            var position=OverlayDisplay.Position(screenBounds,new(width,height),x,y);
            SetWindowPos(hwnd, new IntPtr(-1), position.X,position.Y, 0, 0,
                0x0001 | 0x0010 | 0x0040); // NOSIZE | NOACTIVATE | SHOWWINDOW
        }

        private void RefreshDisplayBounds()
        {
            if(!IsVisible||hwnd==IntPtr.Zero)return;if(IsDragging){dragOffset=null;dragMovePosted=endingDrag=false;if(dragArea.IsMouseCaptured)dragArea.ReleaseMouseCapture();nowPlaying.SetPanelMoving(false);}
            // Preserve the user's normalized placement; a display change must not rewrite the profile.
            screenBounds=OverlayDisplay.Bounds(hwnd)??PointerScreen();
            var limits=OverlayDisplay.Limits(screenBounds,GetDpiForWindow(hwnd),layout.Width*layout.Scale);
            Width=limits.Width;MaxHeight=limits.Height;UpdateLayout();PositionOverlay();LogPresentation("display-changed");
        }

        public void Refresh()
        {
            loading = true;
            var s = main.GetQuickState();
            title.Text = "SoundShot";title.FontSize=19;title.FontWeight=FontWeights.Bold;
            title.ToolTip=s.Preset;
            subtitle.Text = s.Preset;
            for (int i = 0; i < modes.Length; i++)
            {
                modes[i].IsChecked = s.Mode.HasValue && (int)s.Mode.Value == i;
                modes[i].ToolTip = main.HotkeyLabel("mode." + (ListeningMode)i);
            }
            eqSwitch.IsChecked = s.EqEnabled;
            eqSwitch.Content = "Эквалайзер";
            eqSwitch.ToolTip = main.HotkeyLabel("eq");
            compare.Content = Labeled("", "Сравнить", null, vertical: false);
            compare.ToolTip = "Зажмите и держите — услышите звук без эквалайзера и эффектов. " + main.HotkeyLabel("compare") + " — переключить";
            volume.Value = s.Volume;
            volumeText.Text = $"{s.Volume}%";
            mute.IsChecked = s.Muted;
            ((TextBlock)mute.Content).Text = s.Muted ? "" : "";
            micButton.Visibility = s.HasMic ? Visibility.Visible : Visibility.Collapsed;
            micButton.IsChecked = s.MicMuted;
            micSlash.Visibility = s.MicMuted ? Visibility.Visible : Visibility.Collapsed;
            System.Windows.Automation.AutomationProperties.SetItemStatus(micButton, s.MicMuted ? "Микрофон выключен" : "Микрофон включён");
            micButton.ToolTip = (s.MicMuted ? "Нажмите, чтобы включить микрофон" : "Нажмите, чтобы выключить микрофон") + " · " + main.HotkeyLabel("mic");
            voiceCard.Update(main.GetOverlayVoice());

            var save = new StackPanel();
            if (replayContext.Parent is Panel old) old.Children.Remove(replayContext);
            save.Children.Add(new TextBlock{Text="Сохранить откат",TextAlignment=TextAlignment.Center,FontSize=14,FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap});
            save.Children.Add(replayContext);
            save.Children.Add(new TextBlock{Text=main.HotkeyLabel("replay"),TextAlignment=TextAlignment.Center,FontSize=11});
            replayButton.Content=save;
            UpdateReplay(main.ReplayActive,main.ReplaySummary());
            recordButton.Content = Labeled(main.RecordingActive ? "" : "", main.RecordingActive ? "Стоп" : "Запись", main.HotkeyLabel("record"), vertical: true);
            if (recordButton.Content is StackPanel recordLabel && recordLabel.Children[0] is TextBlock recordIcon)
                recordIcon.Foreground = new SolidColorBrush(Color.FromRgb(247,92,113));
            regionButton.Content = Labeled("\uE7A7", "Область", main.HotkeyLabel("shot.region"), vertical: true);
            shotButton.Content = Labeled("", "Снимок", main.HotkeyLabel("shot"), vertical: true);
            footer.Text = waitingForAim ? "Сдвиньте курсор с исходной точки, чтобы выбрать действие. Esc — закрыть" : $"Esc, {main.OverlayKeyText()} или клик снаружи — закрыть";
            RefreshCustom();
            loading = false;
            RefreshOutputs();
            RefreshApps();
        }

        /// <summary>"Динамики (Graphite 2 Pro Max WL)" → "Graphite 2 Pro Max WL"; "LT1080P (NVIDIA …)" → "LT1080P".</summary>
        private static string ShortName(string name)
        {
            int open = name.IndexOf('('), close = name.LastIndexOf(')');
            if (open <= 0 || close < open) return name;
            string before = name[..open].Trim(), inside = name.Substring(open + 1, close - open - 1);
            string[] generic = { "динамики", "speakers", "наушники", "headphones", "headset", "цифровой выход", "digital output", "realtek" };
            return Array.Exists(generic, g => before.StartsWith(g, StringComparison.OrdinalIgnoreCase)) ? inside : before;
        }

        private void RefreshCustom()
        {
            customPanel.Children.Clear();
            var names = main.CustomPresetNames;
            customTitle.Visibility = customBox.Visibility = names.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            foreach (var n in names)
            {
                string name = n;
                var rb = new RadioButton
                {
                    GroupName = "OverlayCustom", Content = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 180 },
                    IsChecked = name == main.ActiveCustomName, Margin = new Thickness(0, 0, 6, 6), Padding = new Thickness(14, 7, 14, 7), ToolTip = name,
                };
                rb.SetResourceReference(StyleProperty, "Segment");
                rb.Click += (_, _) => { main.SelectCustomFromOutside(name); Refresh(); };
                customPanel.Children.Add(rb);
            }
        }

        private void RefreshOutputs()
        {
            outputItems.Children.Clear();
            List<AudioDeviceInfo> list;
            try { list = AudioDevices.ListActiveOutputs(); } catch { return; }
            string? current = DefaultDevice.Get(0);
            var now = list.Find(d => d.Id == current);

            // the button shows only where the sound goes now; the others are in the drop-down
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(Glyph(IsHeadphones(now) ? "\uE7F6" : "\uE7F5", 16));
            var name = new TextBlock { Text = now != null ? ShortName(now.Name) : "Устройство не выбрано", Margin = new Thickness(12, 0, 0, 0), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 1);
            row.Children.Add(name);
            var chevron = Glyph("\uE70D", 11);
            chevron.Margin = new Thickness(10, 0, 0, 0);
            chevron.Opacity = list.Count > 1 ? 1 : 0.35;
            Grid.SetColumn(chevron, 2);
            row.Children.Add(chevron);
            outputButton.FontSize=19;outputButton.Background=Brushes.Transparent;outputButton.BorderThickness=new Thickness(0);outputButton.Content = row;
            outputButton.ToolTip = list.Count > 1 ? "Нажмите, чтобы выбрать другое устройство" : "Других устройств вывода нет";
            outputButton.IsEnabled = list.Count > 1;

            foreach (var d in list)
            {
                var dev = d;
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(Glyph(IsHeadphones(dev) ? "\uE7F6" : "\uE7F5"));
                content.Children.Add(new TextBlock { Text = ShortName(dev.Name), Margin = new Thickness(10, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 340, VerticalAlignment = VerticalAlignment.Center });
                var rb = new RadioButton
                {
                    GroupName = "OverlayOut", Content = content, IsChecked = dev.Id == current,
                    Margin = new Thickness(0, 0, 0, 4), ToolTip = dev.Name, HorizontalContentAlignment = HorizontalAlignment.Left,
                    Padding = new Thickness(12, 9, 12, 9),
                };
                rb.SetResourceReference(StyleProperty, "Segment");
                rb.Click += (_, _) =>
                {
                    var result = DefaultDevice.Set(dev.Id);
                    // Also follow an already selected Windows endpoint: the main window
                    // may still be configuring another device, with its own preset.
                    if (result.PlaybackSelected) main.SelectDeviceFromOutside(dev.Id);
                    Refresh();
                    ShowOutputResult(result);
                };
                outputItems.Children.Add(rb);
            }
        }

        private void ShowOutputResult(DefaultDevice.ChangeResult result)
        {
            // Reposition the popup after its message changes, including at screen edges.
            outputPopup.IsOpen = false;
            outputError.Text = result.PlaybackSelected
                ? "Выход для музыки и видео выбран. Для системных звуков или звонков переключение не удалось. Попробуйте ещё раз."
                : "Не удалось переключить выход звука. Проверьте подключение устройства и попробуйте ещё раз.";
            outputError.Visibility = result.AllRolesSelected ? Visibility.Collapsed : Visibility.Visible;
            outputPopup.IsOpen = !result.AllRolesSelected;
        }

        private static bool IsHeadphones(AudioDeviceInfo? d) =>
            d != null && (d.HasCmEq || d.Name.Contains("Наушники", StringComparison.OrdinalIgnoreCase));

        internal void UpdateReplay(bool enabled, string summary)
        {
            replayButton.IsEnabled=enabled;
            replayContext.Text=summary;
            System.Windows.Automation.AutomationProperties.SetName(replayButton,"Сохранить откат · "+summary);
        }

        private void RefreshApps()
        {
            if (apps.IsMouseCaptureWithin) return;
            apps.Children.Clear();
            string? deviceId = main.CurrentDeviceId;
            List<AppVolumeInfo> list = new();
            if (deviceId != null)
            {
                try { list = AppVolumeMixer.List(deviceId); } catch { }
            }
            if (list.Count == 0)
            {
                var empty = new TextBlock { Text = "Сейчас ни одна программа не играет звук. Запустите музыку, игру или видео — она появится здесь.", FontSize = 12, TextWrapping = TextWrapping.Wrap };
                empty.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
                apps.Children.Add(empty);
                return;
            }
            main.DrawMixer(apps, deviceId, list, home:true, compact:true);
        }
    }
}
