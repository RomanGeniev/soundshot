using GraphiteCompanion.Services;

namespace GraphiteCompanion;

public partial class MainWindow
{
    internal string DefaultOverlayImage=>Controls.StudioArt.Styles[settings.Theme=="Light"?3:0].Path;
    public void OpenStudioGallery(){ShowFromTray();GoTo("Gallery");}
    public OverlayLayout GetOverlayLayout()
    {
        var current=(settings?.Overlay??new OverlayLayout()).Copy().Normalize();
        current.UpgradeStudio();
        return current;
    }
    public void SaveOverlayLayout(OverlayLayout layout)
    {
        if (settings == null) return;
        settings.Overlay = layout.Copy().Normalize();
        ScheduleSave();
    }
}
