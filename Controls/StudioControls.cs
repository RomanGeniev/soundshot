using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GraphiteCompanion.Controls;

public sealed class StudioMeter : Control
{
    public static readonly DependencyProperty FractionProperty = DependencyProperty.Register(nameof(Fraction),typeof(double),
        typeof(StudioMeter),new FrameworkPropertyMetadata(0d,FrameworkPropertyMetadataOptions.AffectsRender));
    public double Fraction {get=>(double)GetValue(FractionProperty);set=>SetValue(FractionProperty,value);}
    public StudioMeter() { IsHitTestVisible=false; Focusable=false; SetResourceReference(ForegroundProperty,"AccentBrush");SetResourceReference(BackgroundProperty,"TrackBrush"); }
    protected override void OnRender(DrawingContext dc)
    {
        int count=Math.Max(1,(int)(ActualWidth/9));
        double step=ActualWidth/count;
        for(int i=0;i<count;i++)
        {
            double height=ActualHeight;
            dc.DrawRoundedRectangle(i<count*Fraction?Foreground:Background,null,
                new Rect(i*step,(ActualHeight-height)/2,step*.61,height),1.6,1.6);
        }
    }
}
