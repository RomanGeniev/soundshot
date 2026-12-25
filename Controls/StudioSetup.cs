using GraphiteCompanion.Services;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace GraphiteCompanion.Controls;
internal sealed class StudioSetup : DockPanel
{
    internal sealed record Screen(string Device,string Label,string Details);
    internal sealed class Draft(string theme,string accent,string image,double opacity,int duration,bool sound,bool mic,HashSet<string> devices)
    {
        public string Theme=theme,Accent=accent,Image=image;
        public double Opacity=opacity;
        public int Duration=duration;
        public bool SystemAudio=sound,Mic=mic,MatchOverlay=true,ImportPath;
        public readonly HashSet<string> Devices=devices;
        public bool PaletteChanged,ThemeChanged,ImageChanged;
        public bool StyleChanged=>PaletteChanged||ImageChanged;
    }

    private readonly Draft draft;
    private readonly bool tour,first,newVisit;
    private readonly List<Screen> screens;
    private readonly string overlayKey,replayKey;
    private int step;
    private readonly TextBlock notice=Label("",13,true);
    private readonly ScrollViewer body=new(){VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled};
    private readonly Dictionary<string,ImageSource> cache=new();
    private readonly Dictionary<string,Border> thumbs=new();
    private readonly Border sample=new(){CornerRadius=new(19)};
    private readonly TextBlock pictureTitle=Label("",16);
    private readonly Slider intensity=new(){Minimum=0,Maximum=100,Margin=new(12,0,10,0)};
    private readonly TextBlock percent=Label("",13,true);
    private readonly Button dark,light;
    public event Action<bool,bool,string>? Finish;
    public void Warning(string text)=>notice.Text=text;

    public StudioSetup(Draft draft,bool tour,bool first,bool newVisit,List<Screen> screens,string overlayKey,string replayKey)
    {
        this.draft=draft;this.tour=tour;this.first=first;this.newVisit=newVisit;
        this.screens=screens;this.overlayKey=overlayKey;this.replayKey=replayKey;
        Margin=new Thickness(25,20,25,20);Focusable=true;
        dark=ActionButton("Тёмная",()=>ChooseTheme("Dark"));
        light=ActionButton("Светлая",()=>ChooseTheme("Light"));
        intensity.SetResourceReference(StyleProperty,"VolumeSlider");
        AutomationProperties.SetName(intensity,"Видимость фона");
        intensity.ValueChanged+=(_,_)=>{
            if(syncing)return;
            draft.ImageChanged=true;draft.Opacity=intensity.Value/100;UpdateSample();
        };
        KeyDown+=(_,e)=>{if(e.Key==Key.Escape){Cancel();e.Handled=true;}};
        if(newVisit&&tour&&string.IsNullOrEmpty(draft.Image)){
            draft.Image=StudioArt.Styles[0].Path;draft.Opacity=.64;
            draft.ImageChanged=true;
        }
        RenderStep();
    }

    private static TextBlock Label(string text,double size=14,bool muted=false)
    {
        var label=new TextBlock{Text=text,FontSize=size,FontWeight=muted?FontWeights.Normal:FontWeights.SemiBold,
            TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
        label.SetResourceReference(TextBlock.ForegroundProperty,muted?"SubTextBrush":"TextBrush");
        return label;
    }
    private static Button ActionButton(string text,Action action,bool primary=false)
    {
        var b=new Button{Content=text,Padding=new(15,9,15,9),FontSize=14,MinHeight=38,Margin=new(3)};
        b.SetResourceReference(StyleProperty,primary?"AccentButton":"GhostButton");
        b.Click+=(_,_)=>action();return b;
    }
    private static Border Card(UIElement content)
    {
        var card=new Border{Child=content,Padding=new(19),CornerRadius=new(16),Margin=new(0,0,0,12)};
        card.SetResourceReference(BackgroundProperty,"CardBrush");return card;
    }
    private static CheckBox Toggle(string text,bool value,Action<bool> changed)
    {
        var toggle=new CheckBox{Content=text,IsChecked=value,Margin=new(0,7,0,7),FontSize=14};
        toggle.SetResourceReference(StyleProperty,"Switch");
        toggle.Click+=(_,_)=>changed(toggle.IsChecked==true);
        return toggle;
    }
    private void Cancel()=>Finish?.Invoke(false,false,"");
    private void Done(string dest="")=>Finish?.Invoke(true,tour,dest);
    private void RenderStep()
    {
        if(notice.Parent is Panel oldFooter)oldFooter.Children.Remove(notice);
        Children.Clear();Warning("");
        var title=step switch{1=>"Что сохранять в откате",2=>"Всё под рукой",_=>tour&&newVisit?
            (first?"Добро пожаловать в SoundShot":"Новый вид SoundShot"):"Оформление"};
        var heading=new StackPanel{Margin=new(0,0,0,16)};
        if(tour){
            var n=Label($"ЗНАКОМСТВО    {step+1}   /   3",12);
            n.SetResourceReference(TextBlock.ForegroundProperty,"AccentBrush");n.Margin=new(0,0,0,5);heading.Children.Add(n);
        }
        heading.Children.Add(Label(title,26));
        heading.Children.Add(Label(step switch{
            1=>"Включите фоновую запись только для нужных экранов. Изменения вступят в силу после завершения настройки.",
            2=>"Откройте нужный раздел сейчас или вернитесь к знакомству из настроек.",
            _=>tour&&!first?"Ваши настройки сохранены. Можно примерить другой стиль или оставить всё как есть.":"Выберите готовый стиль или соберите свой. Его можно изменить в настройках."
        },14,true));
        SetDock(heading,Dock.Top);Children.Add(heading);
        var footer=new DockPanel{Margin=new(0,12,0,0)};
        var right=new StackPanel{Orientation=Orientation.Horizontal};
        SetDock(right,Dock.Right);footer.Children.Add(right);
        if(step>0)right.Children.Add(ActionButton("Назад",()=>{step--;RenderStep();}));
        right.Children.Add(ActionButton(tour&&step<2?"Далее":tour?"Готово":"Применить",()=>{
            if(tour&&step<2){step++;RenderStep();}else Done();
        },true));
        var cancel=ActionButton(tour&&newVisit?"Оставить как есть":"Отмена",Cancel);
        SetDock(cancel,Dock.Left);footer.Children.Add(cancel);notice.Margin=new(10,0,10,0);footer.Children.Add(notice);
        SetDock(footer,Dock.Bottom);Children.Add(footer);
        if(body.Content is Panel previous)previous.Children.Clear();
        body.Content=step switch{1=>Recording(),2=>Guide(),_=>Looks()};
        Children.Add(body);body.ScrollToTop();
    }
    private bool syncing;
    private readonly StackPanel options=new();
    private readonly WrapPanel switches=new();
    private FrameworkElement Looks()
    {
        var container=new Grid();
        container.ColumnDefinitions.Add(new());
        container.ColumnDefinitions.Add(new(){Width=new(416)});
        sample.Margin=new(0,0,22,0);sample.MinHeight=392;container.Children.Add(sample);
        Grid.SetColumn(options,1);container.Children.Add(options);
        if(options.Children.Count>0){UpdateSample();return container;}
        options.VerticalAlignment=VerticalAlignment.Center;
        var grid=new UniformGrid{Columns=2};
        thumbs.Clear();
        foreach(var style in StudioArt.Styles)
        {
            var tile=new Border{Height=78,CornerRadius=new(10),BorderThickness=new(2),Background=(Brush?)Art(style.Path,440)??Brush("#252E3C")};
            var label=Label(style.Title,13);label.Foreground=Brushes.White;
            tile.Child=new Border{Background=Brush("#A00A121F"),Child=label,VerticalAlignment=VerticalAlignment.Bottom,
                Padding=new(10,6,6,6),CornerRadius=new(0,0,8,8)};
            thumbs[style.Path]=tile;
            var button=ActionButton(style.Title,()=>{
                draft.Image=style.Path;draft.Theme=style.Light?"Light":"Dark";draft.Accent=style.Color;
                draft.ImageChanged=draft.ThemeChanged=draft.PaletteChanged=true;draft.ImportPath=false;
                draft.Opacity=style.Light?.52:.64;UpdateSample();
            });
            button.Content=tile;button.Padding=default;button.HorizontalContentAlignment=HorizontalAlignment.Stretch;
            tile.Width=196;AutomationProperties.SetName(button,style.Title);grid.Children.Add(button);
        }
        options.Children.Add(grid);
        var choice=new DockPanel{Margin=new(0,8,0,3)};
        var own=ActionButton("Свой фон…",Custom);SetDock(own,Dock.Right);choice.Children.Add(own);
        pictureTitle.Margin=new(4,0,4,0);pictureTitle.TextWrapping=TextWrapping.NoWrap;pictureTitle.TextTrimming=TextTrimming.CharacterEllipsis;
        choice.Children.Add(pictureTitle);options.Children.Add(choice);
        switches.Children.Clear();switches.Children.Add(dark);switches.Children.Add(light);
        foreach(var item in StudioArt.Styles.Take(5)){
            var b=ActionButton("",()=>{draft.Accent=item.Color;draft.PaletteChanged=true;UpdateSample();});
            b.ToolTip="Акцент · "+item.Title;AutomationProperties.SetName(b,(string)b.ToolTip);
            b.Content=new Border{Background=Brush(item.Color),Width=18,Height=18,CornerRadius=new(9)};
            b.Padding=new(7);switches.Children.Add(b);
        }
        options.Children.Add(switches);
        var line=new DockPanel{Margin=new(4,10,6,4)};percent.Width=42;SetDock(percent,Dock.Right);
        line.Children.Add(percent);line.Children.Add(Label("Видимость фона",14,true));line.Children.Add(intensity);options.Children.Add(line);
        options.Children.Add(Toggle("Использовать этот фон и в оверлее",draft.MatchOverlay,on=>{draft.MatchOverlay=on;if(on)draft.ImageChanged=true;}));
        UpdateSample();
        return container;
    }
    private void ChooseTheme(string theme){draft.Theme=theme;draft.ThemeChanged=draft.PaletteChanged=true;UpdateSample();}
    private void Custom()
    {
        var pick=new OpenFileDialog{Title="Фон SoundShot",Filter=PictureLoader.Filter,CheckFileExists=true};
        if(pick.ShowDialog(Window.GetWindow(this))!=true)return;
        try{
            var path=pick.FileName;
            var image=PictureLoader.Load(path,1200);
            if(draft.ImportPath)cache.Remove(draft.Image+"|1200");
            cache[path+"|1200"]=image;
            draft.Image=path;draft.ImportPath=draft.ImageChanged=true;
            if(draft.Opacity<=.01)draft.Opacity=.5;
            Warning("");UpdateSample();
        }catch(Exception){Warning("Не удалось прочитать изображение. Выберите другой файл.");}
    }
    private static SolidColorBrush Brush(string color)=>new(ThemeManager.Hex(color));
    private ImageBrush? Art(string path,int size)
    {
        if(string.IsNullOrEmpty(path))return null;
        string key=path+"|"+size;
        try{
            if(!cache.TryGetValue(key,out var image))cache[key]=image=PictureLoader.Load(path,size);
            return new ImageBrush(image){Stretch=Stretch.UniformToFill};
        }catch(Exception){return null;}
    }
    private void UpdateSample()
    {
        syncing=true;
        intensity.Value=Math.Clamp(draft.Opacity,0,1)*100;
        intensity.IsEnabled=draft.Image.Length>0;
        percent.Text=intensity.IsEnabled?$"{intensity.Value:0}%":"—";syncing=false;
        var path=draft.Image;
        pictureTitle.Text=path.Length==0?"Без картинки":StudioArt.Name(path)??(draft.ImportPath?System.IO.Path.GetFileName(path):"Свой фон");
        bool day=draft.Theme=="Light"||draft.Theme=="System"&&ThemeManager.IsLight;
        dark.SetResourceReference(StyleProperty,day?"GhostButton":"AccentButton");
        light.SetResourceReference(StyleProperty,day?"AccentButton":"GhostButton");
        foreach(var pair in thumbs)pair.Value.BorderBrush=pair.Key==path?(Brush)FindResource("AccentBrush"):Brushes.Transparent;
        var accent=ThemeManager.FindAccent(draft.Accent).Solid;
        var paint=new SolidColorBrush(accent);
        var ink=day?Brush("#102134"):Brush("#EFF5FF");
        var surface=day?Brush("#F6FAFF"):Brush("#111B2B");
        var backdrop=day?Brush("#DCE4EF"):Brush("#0C111C");
        sample.Background=backdrop;
        var preview=new Grid();
        var art=Art(path,1200);
        if(art!=null)preview.Children.Add(new Border{Background=art,Opacity=draft.Opacity*.78,CornerRadius=new(18)});
        var column=new StackPanel{Margin=new(12),MaxWidth=350,VerticalAlignment=VerticalAlignment.Center};
        preview.Children.Add(column);
        Border Row(UIElement c)=>new(){Background=surface,CornerRadius=new(17),Padding=new(18,16,18,16),Margin=new(0,4,0,4),Child=c};
        TextBlock Text(string text,double size){var t=Label(text,size);t.Foreground=ink;return t;}
        var logo=Text("SoundShot",19);var top=new DockPanel();
        var bars=new StackPanel{Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center,Margin=new(0,0,12,0)};
        foreach(var h in new[]{10,20,28,16,23,10})bars.Children.Add(new Border{Background=paint,Width=3,Margin=new(1,0,1,0),Height=h,CornerRadius=new(2)});
        top.Children.Add(bars);top.Children.Add(logo);column.Children.Add(Row(top));
        var mixer=new StackPanel();mixer.Children.Add(Text("Наушники",18));
        var meter=new Grid{Margin=new(0,18,0,14)};
        meter.ColumnDefinitions.Add(new(){Width=new(68,GridUnitType.Star)});meter.ColumnDefinitions.Add(new(){Width=new(32,GridUnitType.Star)});
        meter.Children.Add(new Border{Background=paint,Height=6,CornerRadius=new(4)});
        var rest=new Border{Background=ink,Opacity=.16,Height=6,CornerRadius=new(4)};
        Grid.SetColumn(rest,1);meter.Children.Add(rest);
        meter.Children.Add(new Border{Background=ink,BorderBrush=paint,BorderThickness=new(2),Height=16,Width=16,CornerRadius=new(8),HorizontalAlignment=HorizontalAlignment.Right});
        mixer.Children.Add(meter);var volume=Text("Громкость   ·   68%",13);volume.Opacity=.7;mixer.Children.Add(volume);column.Children.Add(Row(mixer));
        var action=Text("Сохранить откат",14);action.HorizontalAlignment=HorizontalAlignment.Center;
        action.Foreground=ThemeManager.Contrast(accent,Colors.White)>4.5?Brushes.White:Brush("#091020");
        var save=Row(action);save.Background=paint;column.Children.Add(save);
        sample.Child=preview;
    }
    private FrameworkElement Recording()
    {
        var list=new StackPanel{MaxWidth=800,VerticalAlignment=VerticalAlignment.Center};
        var displays=new StackPanel();displays.Children.Add(Label("Экраны для отката",18));
        foreach(var screen in screens){
            var row=new DockPanel{Margin=new(0,8,0,0)};
            var toggle=Toggle("Повторы",draft.Devices.Contains(screen.Device),enabled=>{
                if(enabled)draft.Devices.Add(screen.Device);else draft.Devices.Remove(screen.Device);
            });
            AutomationProperties.SetName(toggle,"Повторы · "+screen.Label);SetDock(toggle,Dock.Right);row.Children.Add(toggle);
            var info=new StackPanel{Margin=new(0,0,8,0)};info.Children.Add(Label(screen.Label,16));info.Children.Add(Label(screen.Details,13,true));
            row.Children.Add(info);displays.Children.Add(row);
        }
        if(screens.Count==0)displays.Children.Add(Label("Нет доступных экранов. Настроить запись можно позднее.",14,true));
        list.Children.Add(Card(displays));
        var settings=new StackPanel();settings.Children.Add(Label("Длительность отката",18));
        var duration=new WrapPanel{Margin=new(0,9,0,12)};
        foreach(int n in new[]{30,60,180,300,draft.Duration}.Distinct().Order()){
            var b=ActionButton(n%60==0?$"{n/60} мин":$"{n} с",()=>{
                draft.Duration=n;
                foreach(Button choice in duration.Children)choice.SetResourceReference(StyleProperty,(int)choice.Tag==n?"AccentButton":"GhostButton");
            },draft.Duration==n);b.Tag=n;duration.Children.Add(b);
        }
        settings.Children.Add(duration);settings.Children.Add(Toggle("Звук компьютера",draft.SystemAudio,v=>draft.SystemAudio=v));
        settings.Children.Add(Toggle("Микрофон",draft.Mic,v=>draft.Mic=v));list.Children.Add(Card(settings));
        list.Children.Add(Label("Изменение длительности или звука перезапустит накопление отката. Сохраните нужный момент заранее.",13,true));
        return list;
    }
    private FrameworkElement Guide()
    {
        var list=new StackPanel{MaxWidth=830,VerticalAlignment=VerticalAlignment.Center};
        void Item(string title,string description,string action,string destination)
        {
            var row=new DockPanel();var go=ActionButton(action,()=>Done(destination));go.MinWidth=152;go.VerticalAlignment=VerticalAlignment.Center;
            SetDock(go,Dock.Right);row.Children.Add(go);var info=new StackPanel{Margin=new(0,3,14,3)};
            info.Children.Add(Label(title,19));var note=Label(description,14,true);note.Margin=new(0,5,0,0);info.Children.Add(note);
            row.Children.Add(info);list.Children.Add(Card(row));
        }
        Item("Оверлей   ·   "+overlayKey,"Микшер и запись поверх игры. Чтобы примерить новую раскладку, выберите «Изменить вид» → «Раскладка студии». Esc скрывает оверлей.","Открыть оверлей","Overlay");
        Item("Сохранить откат   ·   "+replayKey,"Дождитесь накопления видео на выбранном экране. Готовые ролики и снимки появятся в галерее.","К записи","Record");
        Item("Изменить вид","Переносите и скрывайте блоки. В «Содержимом» можно изменить элементы внутри блока. «Отмена» вернёт исходный вид.","Настроить звук","Edit");
        list.Children.Add(Label("Переход в раздел также применит выбранные настройки.",13,true));return list;
    }
}
