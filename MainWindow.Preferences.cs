using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GraphiteCompanion.Controls;
namespace GraphiteCompanion;

public partial class MainWindow
{
    private readonly List<Button> categories=new();
    private FrameworkElement? themeCard,behaviorCard;
    private readonly StackPanel studioLinks=new();
    private readonly TextBlock hiddenPreference=new(){Text="Блок скрыт. Откройте «Все настройки» и выберите «Изменить вид».",Margin=new Thickness(14),TextWrapping=TextWrapping.Wrap};
    private readonly StackPanel preferencesMenu=new();
    private ViewLayoutGroup? preferenceRows;
    private readonly Expander settingsDetail=new(){Header="Тема, цвет кнопок и свой фон",Margin=new Thickness(0,12,0,8),HorizontalContentAlignment=HorizontalAlignment.Stretch};
    private int category;
    private static readonly string[] sectionNames={"Оформление","Оверлей","Горячие клавиши","Уведомления","Запуск и трей","Мониторы и HDR","Обновления","Все настройки"};
    private void SetupPreferences(SnapBoard board,CanvasCard theme,CanvasCard behavior,ViewLayoutGroup rows)
    {
        themeCard=theme.Element;behaviorCard=behavior.Element;preferenceRows=rows;
        var grid=new Grid();
        grid.ColumnDefinitions.Add(new(){Width=new GridLength(236)});grid.ColumnDefinitions.Add(new());
        var rail=new Border{Child=preferencesMenu,Padding=new Thickness(10,14,10,14),CornerRadius=new CornerRadius(19),BorderThickness=new Thickness(1)};
        rail.SetResourceReference(Border.BackgroundProperty,"CardBrush");rail.SetResourceReference(Border.BorderBrushProperty,"CardBorderBrush");
        var scroller=new ScrollViewer{Content=rail,Margin=new Thickness(0,0,13,0),VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalContentAlignment=VerticalAlignment.Top};
        grid.Children.Add(scroller);
        var icons=new[]{"\uE790","\uE8A7","\uE765","\uEA8F","\uE768","\uE7F4","\uE72C","\uE713"};
        for(int i=0;i<icons.Length;i++){
            int index=i;
            var content=new StackPanel{Orientation=Orientation.Horizontal};
            var icon=new TextBlock{Text=icons[i],FontFamily=(FontFamily)FindResource("IconFont"),FontSize=16,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,10,0)};
            content.Children.Add(icon);
            content.Children.Add(new TextBlock{Text=sectionNames[i],VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.SemiBold});
            var action=new Button{Content=content,Padding=new Thickness(12,13,10,13),Margin=new Thickness(0,1,0,1),HorizontalContentAlignment=HorizontalAlignment.Left};
            action.SetResourceReference(StyleProperty,"OverlayAction");categories.Add(action);
            System.Windows.Automation.AutomationProperties.SetName(action,sectionNames[i]);
            action.Click+=(_,_)=>{
                category=index;
                if(index==7)settingsDetail.IsExpanded=true;
                ShowPreferences(board);board.ScrollHome();UpdateLayoutButton();
            };
            preferencesMenu.Children.Add(action);
        }
        var right=new Grid();Grid.SetColumn(right,1);grid.Children.Add(right);
        right.Children.Add(board);
        var extras=new Border{Child=studioLinks,CornerRadius=new CornerRadius(20),Padding=new Thickness(22),VerticalAlignment=VerticalAlignment.Top};
        extras.SetResourceReference(Border.BackgroundProperty,"CardBrush");
        right.Children.Add(extras);right.Children.Add(hiddenPreference);
        var title=new TextBlock{Text="Оверлей",FontSize=21,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,18)};
        studioLinks.Children.Add(title);
        void ActionRow(Panel host,string label,string command,RoutedEventHandler run){
            var row=new DockPanel{Margin=new Thickness(0,12,0,12)};
            var b=new Button{Content=command,Padding=new Thickness(14,0,14,0),Margin=new Thickness(10,0,0,0)};
            b.SetResourceReference(StyleProperty,"StudioButton");b.Click+=run;
            DockPanel.SetDock(b,Dock.Right);row.Children.Add(b);
            row.Children.Add(new TextBlock{Text=label,TextWrapping=TextWrapping.Wrap,FontSize=14,FontWeight=FontWeights.SemiBold,VerticalAlignment=VerticalAlignment.Center});
            host.Children.Add(row);
        }
        ActionRow(studioLinks,"Расположение блоков и кнопок","Открыть оверлей",(_,_)=>{if(overlay?.IsVisible!=true)ToggleOverlay();});
        ActionRow(studioLinks,"Фон окна и оверлея","Выбрать стиль",OpenStyles);
        ActionRow(studioLinks,"Клавиша вызова и другие сочетания","Настроить",Hotkeys_Click);
        var themePanel=(StackPanel)((Border)themeCard).Child;
        var fields=(StackPanel)themePanel.Children[1];themePanel.Children.Remove(fields);
        settingsDetail.Content=fields;
        settingsDetail.SetResourceReference(ForegroundProperty,"TextBrush");themePanel.Children.Add(settingsDetail);
        ActionRow(themePanel,"Начальная настройка и знакомство","Пройти заново",OpenTour);
        ActionRow(themePanel,"Длительность отката, экраны и звук","Настроить запись",(_,_)=>GoTo("Record"));

        grid.SizeChanged+=(_,_)=>grid.ColumnDefinitions[0].Width=new GridLength(grid.ActualWidth<860?201:246);
        PageSettings.Content=grid;PageSettings.VerticalScrollBarVisibility=ScrollBarVisibility.Disabled;
        ShowPreferences(board);
    }

    private void ShowPreferences(SnapBoard board)
    {
        if(preferenceRows==null||themeCard==null||behaviorCard==null)return;
        preferencesMenu.IsEnabled=!board.Editing;
        int section=category;
        for(int i=0;i<categories.Count;i++){
            categories[i].SetResourceReference(BackgroundProperty,i==section?"SelectedBrush":"CardBrush");
            categories[i].SetResourceReference(ForegroundProperty,i==section?"AccentBrush":"TextBrush");
        }
        static Visibility Show(bool yes)=>yes?Visibility.Visible:Visibility.Collapsed;
        ((Border)studioLinks.Parent).Visibility=Show(section==1);
        board.Visibility=Show(section!=1);
        themeCard.Visibility=Show(section is 0 or 7);
        behaviorCard.Visibility=Show(section>=2);
        BehaviorTitle.Text=section==7?"Приложение":sectionNames[section];
        int[] sections={4,4,3,3,3,4,6,2,6,5};
        bool found=false;
        var rows=preferenceRows.Snapshot();
        for(int i=0;i<sections.Length;i++){
            var row=preferenceRows.OriginalTile(i.ToString());
            bool match=section==7||section==sections[i];
            row.Visibility=Show(match&&rows.Exists(x=>x.Id==i.ToString()&&x.Visible));
            if(row.Visibility==Visibility.Visible&&row.Element.Visibility==Visibility.Visible)found=true;
        }
        bool present=board.Value.Blocks.Exists(x=>x.Visible&&x.Id==(section==0?"Settings.appearance":"Settings.application"));
        hiddenPreference.Visibility=Show(section is not (1 or 7)&&(!present||section!=0&&!found));
    }
}
