using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Collections.Generic;
namespace GraphiteCompanion.Controls;

// WPF measures in device-independent units. Never magnify the page as a bitmap.
// Keep navigation outside the scrollable area on unusually small work areas.
public sealed class StudioViewport : ScrollViewer
{
    protected override Size MeasureOverride(Size size)
    {
        if(Content is Grid grid)
        {
            var home=grid.Children.Count>0 && grid.Children[0].Visibility==Visibility.Visible;
            double minHeight=home?539:334;
            double minWidth=home?658:675;
            if(home && grid.Children[0] is Grid hub){
                hub.MaxHeight=Math.Clamp(size.Height,minHeight,716);
                hub.RowDefinitions[0].Height=new GridLength(size.Height<610?52:58);
                hub.RowDefinitions[5].Height=new GridLength(size.Height<610?86:104);
            }
            bool vertical=size.Height<minHeight;
            bool horizontal=size.Width-(vertical?19:0)<minWidth;
            if(horizontal)vertical=size.Height-19<minHeight;
            grid.MinWidth=minWidth;
            grid.MinHeight=minHeight;
            grid.Height=vertical&&!home?minHeight:double.NaN;
            HorizontalScrollBarVisibility=horizontal?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
            VerticalScrollBarVisibility=vertical?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
        }
        return base.MeasureOverride(size);
    }
}

public sealed class SignalChart:FrameworkElement
{
    public bool Bars {get;set;}
    public int Capacity {get;set;}=112;
    private readonly Queue<double> points=new();
    public void Push(double value)
    {
        if(!double.IsFinite(value))return;
        while(points.Count>=Math.Max(2,Capacity))points.Dequeue();
        points.Enqueue(Math.Clamp(value,0,1));InvalidateVisual();
    }
    public void Clear(){if(points.Count!=0){points.Clear();InvalidateVisual();}}
    public SignalChart(){SetResourceReference(StrokeProperty,"AccentBrush");}
    public static readonly DependencyProperty StrokeProperty=DependencyProperty.Register("Stroke",typeof(Brush),typeof(SignalChart),new FrameworkPropertyMetadata(Brushes.Teal,FrameworkPropertyMetadataOptions.AffectsRender));
    protected override void OnRender(DrawingContext dc)
    {
        var brush=(Brush)GetValue(StrokeProperty);
        double w=ActualWidth,h=ActualHeight;
        if(w<2||h<2)return;
        var line=new Pen(brush,1);
        dc.PushClip(new RectangleGeometry(new Rect(0,0,w,h)));
        dc.PushOpacity(.18);
        if(Bars)dc.DrawLine(line,new(0,h/2),new(w,h/2));
        else for(int i=1;i<=4;i++)dc.DrawLine(line,new(0,h*i/4),new(w,h*i/4));
        dc.Pop();
        double pitch=w/Math.Max(2,Capacity);
        int j=Math.Max(0,Capacity-points.Count);
        if(Bars)
        {
            var p=new Pen(brush,Math.Clamp(pitch*.56,1,4)){StartLineCap=PenLineCap.Round,EndLineCap=PenLineCap.Round};
            foreach(var value in points){double x=(j+++.5)*pitch,y=Math.Max(.6,(h-5)*value*.5);dc.DrawLine(p,new(x,h/2-y),new(x,h/2+y));}
        }
        else if(points.Count>0)
        {
            var shape=new StreamGeometry();double y=0,first=(j+.5)*pitch,last=first;
            using(var ctx=shape.Open()){
                ctx.BeginFigure(new(first,h),true,false);
                foreach(var value in points){
                    last=(j+++.5)*pitch;y=4+(h-8)*(1-value);ctx.LineTo(new(last,y),last>first,false);
                }
                ctx.LineTo(new(last,h),false,false);
            }
            dc.PushOpacity(.13);dc.DrawGeometry(brush,null,shape);dc.Pop();
            dc.DrawGeometry(null,new Pen(brush,2.4){LineJoin=PenLineJoin.Round},shape);
            dc.DrawEllipse(brush,null,new(last,y),3.6,3.6);
        }
        dc.Pop();
    }
}

// A schematic of possible speaker positions. Only a playback callback lights a channel.
public sealed class ChannelDiagram:FrameworkElement
{
    private string? active;
    public string? Active {get=>active;set{active=value;InvalidateVisual();}}
    public ChannelDiagram(){
        SetResourceReference(SignalChart.StrokeProperty,"AccentBrush");
        ToolTip="Л и П — передние каналы, Ц — центральный. ЛБ и ПБ — боковые, ЛТ и ПТ — тыловые. Саб — сабвуфер.";
    }
    protected override void OnRender(DrawingContext dc)
    {
        if(ActualWidth<145)return;
        var accent=(Brush)GetValue(SignalChart.StrokeProperty);
        var text=(Brush)FindResource("TextBrush");var dim=(Brush)FindResource("SubTextBrush");
        double mid=ActualWidth/2,y=ActualHeight/2-9;
        double radius=Math.Min(ActualHeight*.388,mid*.63);
        void Draw(string value,double x,double cy,double font,Brush color,bool icon=false){
           var f=new FormattedText(value,System.Globalization.CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,
           new Typeface(icon?(FontFamily)FindResource("IconFont"):new FontFamily("Segoe UI"),FontStyles.Normal,FontWeights.SemiBold,FontStretches.Normal),font,color,VisualTreeHelper.GetDpi(this).PixelsPerDip);
           dc.DrawText(f,new(x-f.Width/2,cy-f.Height/2));
        }
        dc.PushOpacity(.24);
        foreach(var k in new[]{.33,.47,.61,.75,.89})dc.DrawEllipse(null,new Pen(accent,1),new(mid,y),radius*k,radius*k);
        for(int tick=0;tick<96;tick++){
            var a=tick*Math.PI/48;
            Point At(double r)=>new(mid+r*Math.Cos(a),y+r*Math.Sin(a));
            dc.DrawLine(new Pen(dim,1),At(radius*.92),At(radius*.92+(tick%4==0?8:4)));
        }
        dc.Pop();
        dc.DrawEllipse((Brush)FindResource("SelectedBrush"),new Pen((Brush)FindResource("AccentBorderBrush"),1),new(mid,y),radius*.31,radius*.31);
        Draw("\uE7F6",mid,y,Math.Clamp(radius*.29,20,40),accent,true);
        foreach(var (name,label,a,b) in new (string,string,double,double)[]{
          ("Левый фронт","Спереди слева",-.82,-.72),("Правый фронт","Спереди справа",.82,-.72),("Центр","Центр",0,-1),
          ("Левый бок","Слева",-1.14,0),("Правый бок","Справа",1.14,0),("Сабвуфер","Сабвуфер",0,1),
          ("Левый тыл","Сзади слева",-.82,.72),("Правый тыл","Сзади справа",.82,.72)}){
            bool on=active==name||active=="Левый"&&a<0&&b<0||active=="Правый"&&a>0&&b<0;
            var p=new Point(mid+a*radius,y+radius*b);
            dc.DrawEllipse(on?accent:(Brush)FindResource("GhostBrush"),new Pen(on?accent:(Brush)FindResource("TrackBrush"),1),p,17,17);
            Draw("\uE767",p.X,p.Y,14,on?(Brush)FindResource("AccentSolidTextBrush"):text,true);
            if(radius>=95)Draw(label,p.X,p.Y+26,ActualWidth>=406?11:10,on?accent:dim);
        }
    }
}
