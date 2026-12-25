using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using GraphiteCompanion.Services;

namespace GraphiteCompanion.Controls;

public sealed class GalleryViewer : Window
{
    private readonly Image image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock message = Text("");
    private GalleryItem item;
    private readonly GalleryItem[] playlist;
    private readonly TextBlock caption = Text("");
    private readonly Button previous, next, maximize;
    private Rect restoreBounds;
    private bool fullScreen;
    public string FilePath => item.Path;

    public GalleryViewer(Window? owner, GalleryItem item, IEnumerable<GalleryItem>? playlist = null)
    {
        if (item.Video) throw new ArgumentException("Для видео используйте встроенный проигрыватель галереи.", nameof(item));
        this.item = item;
        this.playlist = (playlist ?? new[] { item }).Where(x => !x.Video).DistinctBy(x => x.Path).ToArray();
        Title = item.Name + " — SoundShot";
        Owner = owner;
        Width = Math.Min(1000, SystemParameters.WorkArea.Width); Height = Math.Min(720, SystemParameters.WorkArea.Height);
        MinWidth = 600; MinHeight = 400; WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.CanResize; ShowInTaskbar = false;
        WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0) });
        SetResourceReference(BackgroundProperty, "CardBrush"); SetResourceReference(ForegroundProperty, "TextBrush");
        SourceInitialized += (_, _) => { if (PresentationSource.FromVisual(this) is HwndSource source) source.CompositionTarget.RenderMode = RenderMode.SoftwareOnly; };
        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new() { Height = GridLength.Auto }); root.RowDefinitions.Add(new()); root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 12), LastChildFill = true };
        var close = Button("✕", Close); close.ToolTip = "Закрыть (Esc)"; AutomationProperties.SetName(close, "Закрыть просмотр"); DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
        maximize = Button("⛶", ToggleFullScreen);
        AutomationProperties.SetName(maximize, "На весь экран");
        maximize.ToolTip = "Развернуть / восстановить"; DockPanel.SetDock(maximize, Dock.Right); header.Children.Add(maximize);
        var external = Button("Во внешней программе", () => { try { Process.Start(new ProcessStartInfo(this.item.Path) { UseShellExecute = true }); } catch (Exception ex) { ShowError(ex.Message); } });
        DockPanel.SetDock(external, Dock.Right); header.Children.Add(external);
        caption.Text = item.Name; caption.FontWeight = FontWeights.SemiBold; caption.TextTrimming = TextTrimming.CharacterEllipsis; caption.ToolTip = item.Path;
        caption.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) maximize.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Button.ClickEvent)); else if (!fullScreen) DragMove(); };
        header.Children.Add(caption); root.Children.Add(header);
        var viewport = new Grid { ClipToBounds = true }; viewport.SetResourceReference(BackgroundProperty, "InsetBrush");
        viewport.Children.Add(image);
        viewport.MouseLeftButtonDown += (_, e) => { if (e.ClickCount == 2) ToggleFullScreen(); e.Handled = true; };
        message.TextWrapping = TextWrapping.Wrap; message.TextAlignment = TextAlignment.Center; message.HorizontalAlignment = HorizontalAlignment.Center; message.Margin = new Thickness(28); message.MaxWidth = 560; viewport.Children.Add(message);
        Grid.SetRow(viewport, 1); root.Children.Add(viewport);
        var controls = new Grid { Margin = new Thickness(0, 12, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        previous = Button("⏮", () => Navigate(-1));
        previous.ToolTip = "Предыдущий снимок (←)";
        AutomationProperties.SetName(previous, "Предыдущий снимок");
        next = Button("⏭", () => Navigate(1));
        next.ToolTip = "Следующий снимок (→)";
        AutomationProperties.SetName(next, "Следующий снимок");
        buttons.Children.Add(previous);
        buttons.Children.Add(next);
        controls.Children.Add(buttons);
        Grid.SetRow(controls, 2); root.Children.Add(controls); var surface = new Border { Child = root, BorderThickness = new Thickness(1) }; surface.SetResourceReference(Border.BackgroundProperty, "CardBrush"); surface.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush"); Content = surface;
        Loaded += (_, _) => LoadCurrent();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { if (fullScreen) ToggleFullScreen(); else Close(); }
            else if (e.Key == Key.F || e.Key == Key.F11) ToggleFullScreen();
            else if (e.Key is Key.Left or Key.Right) Navigate(e.Key == Key.Left ? -1 : 1);
            else return;
            e.Handled = true;
        };
        Closed += (_, _) => image.Source = null;
    }

    private void LoadCurrent()
    {
        image.Source = null;
        Title = item.Name + " — SoundShot"; caption.Text = item.Name; caption.ToolTip = item.Path;
        int index = Array.FindIndex(playlist, x => x.Path == item.Path); previous.IsEnabled = index > 0; next.IsEnabled = index >= 0 && index < playlist.Length - 1;
        try
        {
            message.Text = "";
            using var stream = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = stream;
            bitmap.EndInit();
            bitmap.Freeze();
            image.Source = bitmap;
        }
        catch (Exception ex) { ShowError("Не удалось открыть файл.\n" + ex.Message); }
    }
    private void Navigate(int direction)
    {
        int index = Array.FindIndex(playlist, x => x.Path == item.Path) + direction;
        if (index < 0 || index >= playlist.Length) return;
        item = playlist[index]; LoadCurrent();
    }
    private void ToggleFullScreen()
    {
        if (!fullScreen)
        {
            restoreBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
            var bounds = System.Windows.Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).Bounds;
            var dpi = VisualTreeHelper.GetDpi(this);
            ResizeMode = ResizeMode.NoResize; WindowChrome.SetWindowChrome(this, null);
            Left = bounds.Left / dpi.DpiScaleX; Top = bounds.Top / dpi.DpiScaleY; Width = bounds.Width / dpi.DpiScaleX; Height = bounds.Height / dpi.DpiScaleY;
            fullScreen = true; maximize.Content = "❐"; maximize.ToolTip = "Вернуться в окно (Esc)";
        }
        else
        {
            fullScreen = false; Left = restoreBounds.Left; Top = restoreBounds.Top; Width = restoreBounds.Width; Height = restoreBounds.Height;
            ResizeMode = ResizeMode.CanResize;
            WindowChrome.SetWindowChrome(this, new WindowChrome { CaptionHeight = 0, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(0) });
            maximize.Content = "⛶"; maximize.ToolTip = "На весь экран (F)";
        }
    }
    private void ShowError(string text) { message.Text = text; message.SetResourceReference(ForegroundProperty, "TextBrush"); }
    private static TextBlock Text(string text) { var block = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center }; block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush"); return block; }
    private static Button Button(string text, Action action) { var button = new Button { Content = text, Padding = new Thickness(10, 7, 10, 7) }; button.SetResourceReference(StyleProperty, "GhostButton"); button.Click += (_, _) => action(); return button; }
}

public sealed class ConfirmGalleryDeleteWindow : ThemedDialog
{
    public ConfirmGalleryDeleteWindow(Window? owner, GalleryItem item) : base(owner, "Переместить файл в корзину?", 460)
    {
        Body.Children.Add(new TextBlock { Text = Path.GetFileName(item.Path), FontSize = 15, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var hint = new TextBlock { Text = "Файл исчезнет из галереи. Его можно будет восстановить из корзины Windows.", Margin = new Thickness(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush"); Body.Children.Add(hint);
        Actions(Button("В корзину", "AccentButton", () => DialogResult = true));
    }
}
