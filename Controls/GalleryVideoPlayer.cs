using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using GraphiteCompanion.Services;

namespace GraphiteCompanion.Controls;

// One decoder, even when moving the player between the card and full screen.
// The lifetime belongs to the gallery selection, not to WPF's Loaded/Unloaded events.
internal sealed class GalleryVideoPlayer : Grid, IDisposable
{
    internal const double TransportHeight = 55;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly Image video = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock message = new() { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
    private readonly TextBlock time = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6,0,4,0) };
    private readonly Slider seek = new() { Minimum = 0, Maximum = 1, SmallChange = 5, LargeChange = 15, IsMoveToPointEnabled = true };
    private readonly Slider volume = new() { Minimum = 0, Maximum = 1, Value = .5, SmallChange = .05, LargeChange = .1, Width = 82, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button previous, play, next, sound, full, stop, external;
    private readonly Action<int> navigate;
    private readonly Action close;
    private MediaPlayer? media;
    private Grid? slot;
    private Button? primary;
    private Window? fullscreen;
    private bool ready, playing, dragging, updating, disposed, ended, muted;
    public GalleryItem Item { get; private set; }
    public bool Playing => playing;

    public GalleryVideoPlayer(GalleryItem item, Action<int> navigate, Action close)
    {
        Item = item;
        this.navigate = navigate;
        this.close = close;
        Focusable = true;
        ClipToBounds = true;
        RowDefinitions.Add(new());
        RowDefinitions.Add(new() { Height = new GridLength(TransportHeight) });
        var screen = new Grid { Background = Brushes.Black, ClipToBounds = true, Cursor = Cursors.Hand };
        screen.Children.Add(video);
        screen.Children.Add(message);
        screen.MouseLeftButtonUp += (_, e) => { Focus(); Toggle(); e.Handled = true; };
        Children.Add(screen);

        var bar = new Grid { Margin = new Thickness(6, 0, 6, 3) };
        bar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        bar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var surface = new Border { Child = bar };
        surface.SetResourceReference(Border.BackgroundProperty, "InsetBrush");
        SetRow(surface, 1);
        Children.Add(surface);
        seek.SetResourceReference(StyleProperty, "VolumeSlider");
        AutomationProperties.SetName(seek, "Позиция видео");
        bar.Children.Add(seek);
        seek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => dragging = true));
        seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { dragging = false; Seek(seek.Value); }));
        seek.ValueChanged += (_, _) => { if (!updating) { if (dragging) ShowTime(seek.Value); else Seek(seek.Value); } };

        var strip = new DockPanel();
        SetRow(strip, 1);
        bar.Children.Add(strip);
        previous = Icon("\uE892", "Предыдущее видео", () => navigate(-1));
        play = Icon("\uE768", "Продолжить", Toggle);
        play.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
        next = Icon("\uE893", "Следующее видео", () => navigate(1));
        stop = Icon("\uE71A", "Остановить и вернуться к обложке", close);
        sound = Icon("\uE767", "Выключить звук", () => { muted = !muted; if (!muted && volume.Value == 0) volume.Value = .5; UpdateVolume(); });
        full = Icon("\uE740", "На весь экран (F)", ToggleFullScreen);
        external = Icon("\uE8A7", "Во внешнем плеере", OpenExternal);
        volume.SetResourceReference(StyleProperty, "VolumeSlider");
        AutomationProperties.SetName(volume, "Громкость видео");
        volume.ValueChanged += (_, _) => { muted = false; UpdateVolume(); };
        time.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        foreach (var control in new FrameworkElement[] { full, external, volume, sound })
        {
            DockPanel.SetDock(control, Dock.Right);
            strip.Children.Add(control);
        }
        foreach (var control in new FrameworkElement[] { previous, play, next, stop, time })
            strip.Children.Add(control);
        strip.SizeChanged += (_, _) =>
        {
            volume.Visibility = strip.ActualWidth >= 476 ? Visibility.Visible : Visibility.Collapsed;
            external.Visibility = strip.ActualWidth >= 392 || media == null ? Visibility.Visible : Visibility.Collapsed;
            previous.Visibility = next.Visibility = strip.ActualWidth >= 330 ? Visibility.Visible : Visibility.Collapsed;
            ShowTime(seek.Value);
        };
        timer.Tick += (_, _) => SyncPosition();
        PreviewKeyDown += OnKey;
    }

    private static Button Icon(string glyph, string title, Action run)
    {
        var b = new Button { Width = 32, Height = 30, FontSize = 15, Background = Brushes.Transparent };
        b.SetResourceReference(StyleProperty, "OverlayAction");
        b.SetResourceReference(Control.FontFamilyProperty, "IconFont");
        b.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        Label(b, glyph, title);
        b.Click += (_, _) => run();
        return b;
    }

    private static void Label(Button button, string glyph, string title)
    {
        button.Content = glyph;
        button.ToolTip = title;
        AutomationProperties.SetName(button, title);
    }

    public void Attach(Grid host, Button action, bool hasPrevious, bool hasNext)
    {
        if (Parent is Grid old && old != host) old.Children.Remove(this);
        slot = host;
        primary = action;
        previous.IsEnabled = hasPrevious;
        next.IsEnabled = hasNext;
        if (fullscreen == null && Parent == null) host.Children.Add(this);
        UpdateButtons();
    }

    public void LoadVideo(GalleryItem item, bool autoplay)
    {
        if (disposed) return;
        Release();
        Item = item;
        if (fullscreen != null) fullscreen.Title = item.Name + " — SoundShot";
        message.Text = "Открываем видео…";
        playing = autoplay;
        ended = false;
        play.IsEnabled = true;
        updating = true;
        seek.Value = 0;
        seek.Maximum = 1;
        updating = false;
        UpdateButtons();
        var player = new MediaPlayer { ScrubbingEnabled = true };
        media = player;
        player.MediaOpened += (_, _) =>
        {
            if (player != media) return;
            if (!player.HasVideo) { Fail(); return; }
            ready = true;
            message.Text = "";
            var drawing = new VideoDrawing
            {
                Player = player,
                Rect = new Rect(0, 0, Math.Max(1, player.NaturalVideoWidth), Math.Max(1, player.NaturalVideoHeight))
            };
            video.Source = new DrawingImage(drawing);
            seek.IsEnabled = player.NaturalDuration.HasTimeSpan && player.NaturalDuration.TimeSpan.TotalSeconds > 0;
            seek.Maximum = seek.IsEnabled ? player.NaturalDuration.TimeSpan.TotalSeconds : 1;
            ApplyPlayback();
            SyncPosition();
        };
        player.MediaEnded += (_, _) =>
        {
            if (player != media) return;
            ended = true;
            playing = false;
            ApplyPlayback();
            SyncPosition();
        };
        player.MediaFailed += (_, _) => { if (player == media) Fail(); };
        try
        {
            UpdateVolume();
            player.Open(new Uri(item.Path, UriKind.Absolute));
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidOperationException or FormatException or UnauthorizedAccessException)
        { Fail(); }
        Focus();
    }

    public void Toggle()
    {
        if (disposed) return;
        if (media == null) { LoadVideo(Item, true); return; }
        if (ended) { media.Position = TimeSpan.Zero; ended = false; }
        playing = !playing;
        ApplyPlayback();
    }

    private void ApplyPlayback()
    {
        if (ready && media != null)
        {
            if (playing) { media.Play(); timer.Start(); }
            else { timer.Stop(); media.Pause(); }
        }
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        string action = playing ? "Пауза" : ended ? "Сначала" : media == null ? "Повторить" : "Продолжить";
        Label(play, playing ? "\uE769" : "\uE768", action);
        if (primary != null) primary.Content = action;
        ShowTime(seek.Value);
    }

    private void UpdateVolume()
    {
        bool silent = muted || volume.Value == 0;
        Label(sound, silent ? "\uE74F" : "\uE767", silent ? "Включить звук" : "Выключить звук");
        if (media == null) return;
        media.Volume = volume.Value;
        media.IsMuted = silent;
    }

    private void Seek(double seconds)
    {
        if (media == null || !ready || !seek.IsEnabled) return;
        media.Position = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, seek.Maximum));
        ended = false;
        UpdateButtons();
        SyncPosition();
    }

    private void SyncPosition()
    {
        if (!ready || dragging || media == null) return;
        updating = true;
        seek.Value = ended ? seek.Maximum : media.Position.TotalSeconds;
        updating = false;
        ShowTime(seek.Value);
    }

    private void ShowTime(double seconds)
    {
        static string Stamp(double s) => TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
        string total = seek.IsEnabled ? Stamp(seek.Maximum) : "—";
        time.Text = Stamp(seconds) + (ActualWidth < 390 && seek.Maximum >= 3600 ? "" : " / " + total);
        time.ToolTip = Stamp(seconds) + " / " + total;
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { if (fullscreen != null) fullscreen.Close(); else close(); }
        else if (e.Key is Key.F or Key.F11) ToggleFullScreen();
        else if (e.Key == Key.Space) { if (!e.IsRepeat) Toggle(); }
        else if (e.Key is Key.Left or Key.Right)
        {
            int step = e.Key == Key.Left ? -1 : 1;
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0) navigate(step);
            else if (e.OriginalSource is Slider) return;
            else Seek(seek.Value + step * 5);
        }
        else return;
        e.Handled = true;
    }

    private void ToggleFullScreen()
    {
        if (fullscreen != null) { fullscreen.Close(); return; }
        if (disposed || slot == null || Window.GetWindow(slot) is not Window owner) return;
        var window = new Window
        {
            Owner = owner, Title = Item.Name + " — SoundShot", WindowStyle = WindowStyle.None,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 480, Height = 320,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Background = Brushes.Black
        };
        fullscreen = window;
        slot.Children.Remove(this);
        window.Content = this;
        window.Closed += (_, _) =>
        {
            fullscreen = null;
            window.Content = null;
            if (disposed || slot == null) return;
            slot.Children.Add(this);
            Label(full, "\uE740", "На весь экран (F)");
            Focus();
        };
        Label(full, "\uE73F", "Вернуться в галерею (Esc)");
        window.Show();
        window.WindowState = WindowState.Maximized;
        Focus();
    }

    private void OpenExternal()
    {
        playing = false;
        ApplyPlayback();
        try { Process.Start(new ProcessStartInfo(Item.Path) { UseShellExecute = true }); }
        catch (Exception) { message.Text = "Не удалось открыть внешний плеер."; }
    }

    private void Fail()
    {
        Release();
        external.Visibility = Visibility.Visible;
        message.Text = "Не удалось открыть видео. Повторите попытку или откройте файл во внешнем плеере.";
        UpdateButtons();
    }

    private void Release()
    {
        timer.Stop();
        dragging = ready = playing = ended = false;
        seek.IsEnabled = false;
        var old = media;
        media = null;
        video.Source = null;
        old?.Close();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Release();
        fullscreen?.Close();
        slot?.Children.Remove(this);
        slot = null;
        primary = null;
    }
}
