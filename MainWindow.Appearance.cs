using System;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using GraphiteCompanion.Services;
using Microsoft.Win32;

namespace GraphiteCompanion
{
    // Theme (dark / light / system), accent colour and small UI animations.
    public partial class MainWindow
    {
        private bool refreshingThemeChoices;
        private Controls.BackgroundColorSettings? backgroundColors;
        // Editors can wrap or hide the swatches. Keep references independent of
        // their current visual parent so the selected marker follows the palette.
        private readonly System.Collections.Generic.List<RadioButton> accentDots=new();
        private bool UseScenery=>!settings.PlainStudioBackground && string.IsNullOrEmpty(settings.BackgroundImagePath) && string.IsNullOrEmpty(settings.BackgroundColor);
        private string StudioPath=>UseScenery?Controls.StudioArt.Styles[settings.Theme=="Light"?3:0].Path:settings.BackgroundImagePath??"";
        private double StudioOpacity=>UseScenery?.66:settings.BackgroundImageOpacity;
        private void RefreshBackdrop(){
            AppBackgroundPicture.Apply(StudioPath,StudioOpacity);
            if(StyleSample!=null){
                StyleSample.Background=AppBackgroundPicture.Background is ImageBrush image
                    ? new ImageBrush(image.ImageSource){Stretch=Stretch.UniformToFill,AlignmentY=AlignmentY.Top}
                    : AppBackgroundPicture.Background;
                StyleName.Text=Controls.StudioArt.Name(StudioPath)??(StudioPath.Length>0?"Свой фон":"Однотонный фон");
                StyleDetail.Text=(settings.Theme switch{"Light"=>"Светлая","System"=>"Системная",_=>"Тёмная"})+" тема"+(StudioPath.Length>0?$"    ·    Затемнение {1-StudioOpacity:P0}":"");
            }
            (BackgroundImageHost.Content as Controls.BackgroundImageSettings)?.Refresh();
        }
        private void InitAppearance()
        {
            if (settings.NavigationLayoutVersion < 1)
            {
                settings.SidebarCollapsed = false;
                settings.NavigationLayoutVersion = 1;
            }
            ApplySidebarLayout();
            foreach (var a in ThemeManager.Accents)
            {
                var dot = new RadioButton
                {
                    GroupName = "Accent", Tag = a.Key, ToolTip = a.Name,
                    Background = new LinearGradientBrush(a.A, a.B, new Point(0, 0), new Point(1, 1)),
                    IsChecked = a.Key == ThemeManager.Current.Key,
                };
                dot.SetResourceReference(StyleProperty, "AccentDot");
                System.Windows.Automation.AutomationProperties.SetName(dot, a.Name);
                dot.Checked += (_, _) => { if (initialized && !refreshingThemeChoices) { settings.Accent = a.Key; ApplyTheme(); } };
                accentDots.Add(dot);
                AccentPanel.Children.Add(dot);
            }
            ThemeDark.IsChecked = settings.Theme == "Dark";
            ThemeLight.IsChecked = settings.Theme == "Light";
            ThemeSystem.IsChecked = settings.Theme == "System";
            BackgroundColorHost.Content = backgroundColors = new Controls.BackgroundColorSettings(() => settings.BackgroundColor, value => { settings.BackgroundColor = value; ApplyTheme(); });
            BackgroundImageHost.Content = new Controls.BackgroundImageSettings(()=>StudioPath,()=>StudioOpacity,(path,opacity)=>{settings.BackgroundImagePath=path;settings.PlainStudioBackground=string.IsNullOrEmpty(path);settings.BackgroundImageOpacity=opacity;RefreshBackdrop();ScheduleSave();});
            RefreshBackdrop();
            RefreshThemeChoices();
            RefreshCustomAccent();
            var accent = ThemeManager.Current;
            tray.SetAccent(accent.A, accent.B);
            Icon = tray.CreateWindowIcon();

            // follow Windows light/dark switch when "Как в Windows" is selected
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && settings.Theme == "System")
                    Dispatcher.BeginInvoke(new Action(ApplyTheme));
            };
        }

        private void SidebarToggle_Click(object sender, RoutedEventArgs e)
        {
            settings.SidebarCollapsed = !settings.SidebarCollapsed;
            ApplySidebarLayout(animate: true);
            ScheduleSave();
        }

        private void ApplySidebarLayout(bool animate = false)
        {
            bool collapsed = settings.SidebarCollapsed;
            foreach (var child in SidebarNavigation.Children)
                if (child is RadioButton { Content: StackPanel content } && content.Children.Count > 1)
                    content.Children[1].Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
            string action = collapsed ? "Показать подписи разделов" : "Свернуть подписи разделов";
            SidebarToggle.ToolTip = action;
            SidebarToggle.Content = collapsed ? "\uE70D" : "\uE70E";
            AutomationProperties.SetName(SidebarToggle, action);
        }

        private void Theme_Checked(object sender, RoutedEventArgs e)
        {
            if (!initialized || refreshingThemeChoices) return;
            settings.Theme = (string)((FrameworkElement)sender).Tag;
            settings.BackgroundColor = null;
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            if (shutdownStarted) return;
            // switching the Fluent theme re-creates control templates, which resets scroll positions;
            // remember them so the window stays where the user was
            var scrollers = new[] { SidebarScroll, EffectsScroll, PageMic, PageRecord, PresetScroll, PageSettings, PageAutoClicker };
            var offsets = Array.ConvertAll(scrollers, s => s.VerticalOffset);
            void RestoreScroll()
            {
                for (int i = 0; i < scrollers.Length; i++) scrollers[i].ScrollToVerticalOffset(offsets[i]);
            }

            ThemeManager.Apply(settings.Theme, settings.Accent, settings.BackgroundColor);
            RefreshCustomAccent();
            RefreshThemeChoices();
            backgroundColors?.Refresh();RefreshBackdrop();
            var accent = ThemeManager.Current;
            tray.SetAccent(accent.A, accent.B);
            Icon = tray.CreateWindowIcon();

            // controls created in code took their colours at creation time - rebuild them
            OutputEffectsGrid.Children.Clear();
            MicEffectsGrid.Children.Clear();
            outputCards.Clear();
            micCards.Clear();
            BuildEffectCards();
            BuildMonitorRows();
            FlushEffects();
            ReloadEffects();
            osd?.Close();
            osd = null;

            RestoreScroll();
            Dispatcher.BeginInvoke(new Action(RestoreScroll), System.Windows.Threading.DispatcherPriority.Loaded);
            Dispatcher.BeginInvoke(new Action(RestoreScroll), System.Windows.Threading.DispatcherPriority.ContextIdle);

            // soft cross-fade of the whole window
            if (Content is UIElement root)
                root.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(260))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop });
            ScheduleSave();
        }

        private void RefreshCustomAccent()
        {
            var color = ThemeManager.FindAccent(settings.CustomAccent).Solid;
            CustomAccentBox.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            CustomAccentPreview.Background = new SolidColorBrush(color);
            CustomAccentHint.Text = ThemeManager.TryCustomColor(settings.Accent, out _)
                ? "Используется ваш цвет. Он сохранится после перезапуска."
                : "Выберите цвет в палитре или введите код #RRGGBB.";
        }

        private void RefreshThemeChoices()
        {
            refreshingThemeChoices = true;
            try
            {
                foreach(var dot in accentDots)dot.IsChecked=(string)dot.Tag==ThemeManager.FindAccent(settings.Accent).Key;
                bool standard = !ThemeManager.TryCustomColor(settings.BackgroundColor, out _);
                ThemeDark.IsChecked = standard && settings.Theme == "Dark";
                ThemeLight.IsChecked = standard && settings.Theme == "Light";
                ThemeSystem.IsChecked = standard && settings.Theme == "System";
            }
            finally { refreshingThemeChoices = false; }
        }

        private void SetCustomAccent(string value)
        {
            if (!ThemeManager.TryCustomColor(value, out var color))
            {
                CustomAccentHint.Text = "Введите 6 шестнадцатеричных цифр после #. Например, #7C5CFC.";
                return;
            }
            settings.CustomAccent = settings.Accent = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
            ApplyTheme();
        }

        private void ChooseCustomAccent_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Controls.AccentColorWindow(this, ThemeManager.FindAccent(settings.CustomAccent).Solid);
            if (dialog.ShowDialog() == true) SetCustomAccent(dialog.SelectedHex);
        }

        private void ApplyCustomAccent_Click(object sender, RoutedEventArgs e) => SetCustomAccent(CustomAccentBox.Text);
        private void CustomAccentBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter) { SetCustomAccent(CustomAccentBox.Text); e.Handled = true; }
        }

        /// <summary>Slide-up + fade-in for the page that just became visible.</summary>
        private static void AnimatePage(FrameworkElement page)
        {
            var shift = new TranslateTransform();
            page.RenderTransform = shift;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(230);
            page.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        }
    }
}
