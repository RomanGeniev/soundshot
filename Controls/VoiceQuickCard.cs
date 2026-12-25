using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;

namespace GraphiteCompanion.Controls
{
    public sealed class VoiceQuickCard : StackPanel
    {
        private readonly List<(Button Button, int Value)> buttons = new();
        private static readonly ControlTemplate Template = (ControlTemplate)XamlReader.Parse("""
            <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Button">
              <Border x:Name="b" Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}" BorderThickness="1" CornerRadius="8" Padding="2,5">
                <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="b" Property="Opacity" Value="0.75"/></Trigger>
                <Trigger Property="IsPressed" Value="True"><Setter TargetName="b" Property="Opacity" Value="0.55"/></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
            """);

        public VoiceQuickCard(Action<int> select)
        {
            Margin = new Thickness(0, 10, 0, 0);
            var title = new TextBlock { Text = "Голос", FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) };
            title.SetResourceReference(TextBlock.ForegroundProperty, "SubTextBrush");
            Children.Add(title);
            var row = new UniformGrid { Columns = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
            var labels = new[] { "Обычный", "Монстр", "Мульт", "Мужской", "Женский" };
            for (int i = 0; i < labels.Length; i++)
            {
                int value = i - 1;
                var content = new StackPanel();
                content.Children.Add(Wave(i));
                content.Children.Add(new TextBlock { Text = labels[i], FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) });
                var button = new Button { Content = content, Template = Template, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 0, i == 4 ? 0 : 4, 0), Cursor = System.Windows.Input.Cursors.Hand };
                button.Click += (_, _) => select(value);
                AutomationProperties.SetName(button, "Голос: " + labels[i]);
                HelpTips.Set(button, value < 0 ? "Обычный голос: отключить Magic Voice. Остальная обработка микрофона сохраняется." : "Включить Magic Voice: " + labels[i] + ". Применяется к выбранному совместимому микрофону io / C-Media.");
                buttons.Add((button, value)); row.Children.Add(button);
            }
            Children.Add(row);
            Visibility = Visibility.Collapsed;
        }

        private static FrameworkElement Wave(int i)
        {
            var bars=new StackPanel{Orientation=Orientation.Horizontal,HorizontalAlignment=HorizontalAlignment.Center,Height=34};
            int[][] shapes=[[4,12,25,11,18,8,12,6,4],[25,19,10,7,5,7,10,13,22],[7,15,7,21,11,24,7,12,7],[10,20,7,9,16,7,6,14,7],[4,9,16,12,6,22,18,8,4]];
            foreach(int height in shapes[i]){
                var bar=new Border{CornerRadius=new CornerRadius(2),Height=height,Width=2.4,Margin=new Thickness(1,0,1,0)};
                bar.SetResourceReference(Border.BackgroundProperty,new[]{"AccentBrush","WarnBrush","VoicePurpleBrush","SubTextBrush","SubTextBrush"}[i]);
                bars.Children.Add(bar);
            }
            return bars;
        }

        public void Update(OverlayVoiceState state)
        {
            Visibility = state.Available ? Visibility.Visible : Visibility.Collapsed;
            foreach (var (button, value) in buttons)
            {
                bool active = state.Selected == value;
                button.SetResourceReference(Button.BackgroundProperty, active ? "SelectedBrush" : "InsetBrush");
                button.SetResourceReference(Button.ForegroundProperty, active ? "AccentBrush" : "SubTextBrush");
                button.SetResourceReference(Button.BorderBrushProperty, active ? "AccentBrush" : "CardBorderBrush");
                AutomationProperties.SetItemStatus(button, active ? "Выбран" : "Не выбран");
            }
        }
    }
}
