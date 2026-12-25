using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace GraphiteCompanion.Services
{
    /// <summary>Light / dark theme and accent colour, switched live (all colours are DynamicResource).</summary>
    public static class ThemeManager
    {
        public sealed record AccentInfo(string Key, string Name, Color A, Color B, Color Solid);

        public static readonly AccentInfo[] Accents =
        {
            new("Violet",  "Фиолетовый", Hex("#5B8CFF"), Hex("#9B6BFF"), Hex("#6E97FF")),
            new("Red",     "Красный",    Hex("#FF4D6D"), Hex("#FF8A3D"), Hex("#FF5C7A")),
            new("Green",   "Зелёный",    Hex("#22C55E"), Hex("#14B8A6"), Hex("#34D399")),
            new("Cyan",    "Бирюзовый",  Hex("#81FFEC"), Hex("#29BFEC"), Hex("#59E6D7")),
            new("Orange",  "Оранжевый",  Hex("#F97316"), Hex("#F43F5E"), Hex("#FB923C")),
            new("Pink",    "Розовый",    Hex("#EC4899"), Hex("#8B5CF6"), Hex("#F472B6")),
        };

        public static AccentInfo Current { get; private set; } = Accents[0];
        public static bool IsLight { get; private set; }

        public static AccentInfo FindAccent(string? key)
        {
            if (TryCustomColor(key, out var color))
                return new AccentInfo($"#{color.R:X2}{color.G:X2}{color.B:X2}", "Свой цвет", color, color, color);
            return Array.Find(Accents, a => a.Key == key) ?? Accents[0];
        }

        public static bool TryCustomColor(string? text, out Color color)
        {
            color = default;
            text = text?.Trim();
            if (text is not { Length: 7 } || text[0] != '#' ||
                !uint.TryParse(text.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier,
                    System.Globalization.CultureInfo.InvariantCulture, out uint rgb)) return false;
            color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
            return true;
        }

        private static double Luminance(Color c)
        {
            static double Channel(byte b) { double v = b / 255.0; return v <= .04045 ? v / 12.92 : Math.Pow((v + .055) / 1.055, 2.4); }
            return .2126 * Channel(c.R) + .7152 * Channel(c.G) + .0722 * Channel(c.B);
        }

        public static bool SystemUsesLight()
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v && v == 1;
            }
            catch { return false; }
        }

        /// <param name="theme">"Dark", "Light" or "System".</param>
        public static void Apply(string theme, string accentKey, string? backgroundColor = null)
        {
            bool customBackground = TryCustomColor(backgroundColor, out var background);
            bool light = customBackground ? Luminance(background) > .179 : theme == "Light" || (theme == "System" && SystemUsesLight());
            IsLight = light;
            var accent = FindAccent(accentKey);
            Current = accent;
            var r = Application.Current.Resources;

            void Set(string key, string hex) => r[key] = Freeze(new SolidColorBrush(Hex(hex)));

            if (light)
            {
                Set("BgBrush", "#F3F5FA"); Set("CardBrush", "#FFFFFF"); Set("CardHoverBrush", "#F2F5FB");
                Set("CardBorderBrush", "#DDE3EE"); Set("InsetBrush", "#EEF1F7"); Set("TextBrush", "#141A25");
                Set("SubTextBrush", "#5B667A"); Set("TrackBrush", "#D7DDE8"); Set("GoodBrush", "#08754F");
                Set("WarnBrush", "#895313"); Set("GhostBrush", "#EEF1F7"); Set("GhostHoverBrush", "#E3E8F2");
                Set("GhostPressedBrush", "#D6DDEB"); Set("MutedBgBrush", "#FFE3E8"); Set("MutedFgBrush", "#AD2041");
                Set("SwitchOffBrush", "#C5CDDB"); Set("PopupBrush", "#F7FFFFFF"); Set("BannerBrush", "#FFF4DD");
                Set("BannerBorderBrush", "#F2D492"); Set("ZeroLineBrush", "#C9D1DF");
                r["SelectedBrush"] = Freeze(new SolidColorBrush(Mix(Hex("#FFFFFF"), accent.Solid, 0.12)));
            }
            else
            {
                Set("BgBrush", "#0A0D14"); Set("CardBrush", "#141A25"); Set("CardHoverBrush", "#1A2132");
                Set("CardBorderBrush", "#252E3D"); Set("InsetBrush", "#0D121C"); Set("TextBrush", "#F2F6FC");
                Set("SubTextBrush", "#A6B4C7"); Set("TrackBrush", "#313C50"); Set("GoodBrush", "#3DDC97");
                Set("WarnBrush", "#F5A524"); Set("GhostBrush", "#1A2132"); Set("GhostHoverBrush", "#232C42");
                Set("GhostPressedBrush", "#2B3550"); Set("MutedBgBrush", "#3A2330"); Set("MutedFgBrush", "#FF7A90");
                Set("SwitchOffBrush", "#2A3347"); Set("PopupBrush", "#F2121722"); Set("BannerBrush", "#2A200C");
                Set("BannerBorderBrush", "#5C4512"); Set("ZeroLineBrush", "#2A3347");
                r["SelectedBrush"] = Freeze(new SolidColorBrush(Mix(Hex("#141A25"), accent.Solid, 0.16)));
            }

            if(customBackground)
            {
                void Paint(string key,Color color)=>r[key]=Freeze(new SolidColorBrush(color));
                Color foreground=light?Colors.Black:Colors.White;
                Color card=Mix(background,light?Colors.White:Colors.Black,light ? .92 : .62);
                Color inset=Mix(background,light?Colors.White:Colors.Black,light ? .84 : .74);
                Color sub=Mix(foreground,background,.25);
                if(Contrast(sub,background)<4.5)sub=foreground;
                Paint("BgBrush",background);Paint("CardBrush",card);Paint("InsetBrush",inset);
                Paint("CardHoverBrush",Mix(background,light?Colors.White:Colors.Black,light ? .85 : .52));
                Paint("CardBorderBrush",Mix(background,light?Colors.Black:Colors.White,.18));
                Paint("GhostBrush",inset);Paint("GhostHoverBrush",Mix(background,light?Colors.White:Colors.Black,light ? .72 : .46));
                Paint("GhostPressedBrush",Mix(background,light?Colors.White:Colors.Black,light ? .62 : .36));
                Paint("TrackBrush",Mix(card,foreground,.18));Paint("SwitchOffBrush",Mix(card,foreground,.24));
                Paint("TextBrush",foreground);Paint("SubTextBrush",sub);
                Paint("PopupBrush",WithAlpha(card,0xF7));
                Paint("SelectedBrush",Mix(card,accent.Solid,light ? .12 : .16));
            }

            Color surface = ((SolidColorBrush)r["CardBrush"]).Color;
            Color backdrop = ((SolidColorBrush)r["BgBrush"]).Color;
            Color readable = accent.Solid;
            Color toward = light ? Colors.Black : Colors.White;
            for (int i=0; i<20 && Contrast(readable,surface)<4.5; i++) readable=Mix(readable,toward,.1);
            Color onAccent = Luminance(readable) > .179 ? Colors.Black : Colors.White;
            Color begin=accent.A, end=accent.B;
            Color text = Luminance(Mix(begin,end,.5)) > .179 ? Colors.Black : Colors.White;
            Color opposite = text == Colors.Black ? Colors.White : Colors.Black;
            for(int i=0;i<20 && Contrast(begin,text)<4.5;i++) begin=Mix(begin,opposite,.1);
            for(int i=0;i<20 && Contrast(end,text)<4.5;i++) end=Mix(end,opposite,.1);
            r["AccentBrush"] = Freeze(new SolidColorBrush(readable));
            r["AccentSolidTextBrush"] = Freeze(new SolidColorBrush(onAccent));
            r["AccentTextBrush"] = Freeze(new SolidColorBrush(text));
            r["MenuBrush"] = Freeze(new SolidColorBrush(Mix(backdrop,surface,.62)));
            Set("StudioBlueBrush",light?"#2761B0":"#83BEFF");Set("VoicePurpleBrush",light?"#7050BA":"#BEA2FF");
            r["StudioOutputBrush"] = Freeze(new LinearGradientBrush(Mix(surface,accent.A,light?.105:.14),surface,25));
            r["StudioCaptureBrush"] = Freeze(new LinearGradientBrush(Mix(surface,accent.B,light?.075:.095),surface,55));
            r["AccentBorderBrush"] = Freeze(new SolidColorBrush(WithAlpha(accent.Solid, 0x60)));
            r["AccentGradient"] = Freeze(new LinearGradientBrush(begin, end, new Point(0, 0), new Point(1, 1)));
            r["CurveFillBrush"] = Freeze(new LinearGradientBrush(WithAlpha(accent.A, 0x55), WithAlpha(accent.B, 0x08), 90));
            r["SpectrumBrush"] = Freeze(new LinearGradientBrush(WithAlpha(accent.Solid, light ? (byte)0x55 : (byte)0x46), WithAlpha(accent.B, 0x0C), 90));

            try { Application.Current.ThemeMode = light ? ThemeMode.Light : ThemeMode.Dark; } catch { }
        }

        private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
        public static double Contrast(Color a,Color b) => (Math.Max(Luminance(a),Luminance(b))+.05)/(Math.Min(Luminance(a),Luminance(b))+.05);

        public static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

        private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t), (byte)(a.G + (b.G - a.G) * t), (byte)(a.B + (b.B - a.B) * t));
    }
}


