using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Controls.Primitives;
using GraphiteCompanion.Services;
namespace GraphiteCompanion.Controls;

public sealed class CanvasCard
{
    public string Id { get; }
    public string Name { get; }
    public FrameworkElement Element { get; }
    public int Zone { get; }
    public bool Visible { get; }
    public List<ViewLayoutGroup> Inside { get; } = new();
    public FrameworkElement? Options { get; set; }
    public string InsideLabel { get; set; } = "Содержимое";
    public bool Resizable { get; set; } = true;
    public bool Optional { get; set; }
    public IEnumerable<ViewLayoutGroup> AllGroups => Inside.SelectMany(g=>g.AllGroups);
    public CanvasCard(string id, string name, FrameworkElement element, int zone = 1, bool visible = true) { Id = id; Name = name; Element = element; Zone = zone; Visible = visible; }
}
public sealed partial class SnapBoard : UserControl
{
    // Fluent's default scrollbar floats above content, including resize handles.
    // Give it a separate permanent column in every theme, with native scroll parts.
    private static readonly ControlTemplate BoardScrollTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ScrollViewer">
          <Grid Background="{TemplateBinding Background}">
            <Grid.ColumnDefinitions><ColumnDefinition Width="*"/><ColumnDefinition Width="17"/></Grid.ColumnDefinitions>
            <ScrollContentPresenter x:Name="PART_ScrollContentPresenter" Grid.Column="0" Content="{TemplateBinding Content}" ContentTemplate="{TemplateBinding ContentTemplate}" CanContentScroll="{TemplateBinding CanContentScroll}" ClipToBounds="True"/>
            <ScrollBar x:Name="PART_VerticalScrollBar" Grid.Column="1" Orientation="Vertical" Minimum="0" Maximum="{TemplateBinding ScrollableHeight}" ViewportSize="{TemplateBinding ViewportHeight}" Value="{TemplateBinding VerticalOffset}" Visibility="{TemplateBinding ComputedVerticalScrollBarVisibility}"/>
          </Grid>
        </ControlTemplate>
        """);
    private static readonly ControlTemplate MenuTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" TargetType="ContextMenu">
          <Border Background="{DynamicResource CardBrush}" BorderBrush="{DynamicResource CardBorderBrush}" BorderThickness="1" CornerRadius="9" Padding="4"><ItemsPresenter/></Border>
        </ControlTemplate>
        """);
    private static readonly ControlTemplate MenuItemTemplate = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("""
        <ControlTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="MenuItem">
          <Border x:Name="surface" Background="Transparent" CornerRadius="6" Padding="12,8"><ContentPresenter ContentSource="Header" RecognizesAccessKey="True"/></Border>
          <ControlTemplate.Triggers><Trigger Property="IsHighlighted" Value="True"><Setter TargetName="surface" Property="Background" Value="{DynamicResource GhostHoverBrush}"/></Trigger></ControlTemplate.Triggers>
        </ControlTemplate>
        """);
    private readonly List<CanvasCard> cards;
    private readonly double leftWeight, rightWeight;
    private readonly Dictionary<string, EditTile> tiles = new();
    private readonly StackPanel full = new(), left = new(), right = new();
    private readonly Grid columns = new();
    private readonly StackPanel toolbar = new(), library = new(), options = new();
    private readonly Border toolbarSurface = new();
    private readonly ScrollViewer inlineLibrary = new(){Visibility=Visibility.Collapsed,MaxHeight=115,
        HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    private readonly ScrollViewer scroll;
    private readonly Grid root = new() { MinHeight = 64 };
    private readonly Popup libraryPopup = new() { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Top };
    private readonly Popup optionsPopup = new() { StaysOpen = false, AllowsTransparency = true, Placement = PlacementMode.Top };
    private ContextMenu? currentMenu;
    private readonly FloatingTools toolsLayer = new();
    private CanvasLayout? dragOriginal;
    private Dictionary<string, Rect> dragSlots = new();
    private readonly StackPanel body = new();
    private readonly CanvasBoardPanel canvas=new();
    private double dragWidth;
    internal FrameworkElement DragSurface => root;
    internal void ScrollHome()=>scroll.ScrollToTop();
    internal void ScrollEditing(int delta)=>scroll.ScrollToVerticalOffset(scroll.VerticalOffset-delta);
    private CanvasLayout state = new(), original = new();
    private string? active;
    private readonly Stack<(string Name, IReadOnlyList<ViewLayoutGroup> Groups)> path = new();
    public bool SingleColumn { get; set; }
    private IEnumerable<ViewLayoutGroup> ActiveGroups => path.Count>0 ? path.Peek().Groups : cards.FirstOrDefault(c=>c.Id==active)?.Inside ?? Enumerable.Empty<ViewLayoutGroup>();
    private IEnumerable<ViewLayoutGroup> AllGroups => cards.SelectMany(c=>c.AllGroups);
    private Window? owner;
    private Button? addButton;
    private EditTile? selectedElement;
    private readonly WrapPanel selectionTools = new() { Margin = new Thickness(4, 4, 4, 0) };
    public bool Editing { get; private set; }
    public string? ActiveBlock => active;
    public FrameworkElement? Appearance { get; set; }
    public List<(string Label,Action Add)> AddActions { get; } = new();
    public event Action<bool>? Finished;
    public event Action? ModeChanged;
    public CanvasLayout Value => state.Copy();
    public SnapBoard(IEnumerable<CanvasCard> source, CanvasLayout? saved = null, double leftWeight = 1, double rightWeight = 1)
    {
        cards = source.ToList(); foreach(var card in cards) CanvasParts.Enrich(card); this.leftWeight = leftWeight; this.rightWeight = rightWeight;
        toolbarSurface.Child = toolbar; toolbarSurface.Padding = new Thickness(8); toolbarSurface.CornerRadius = new CornerRadius(12);
        toolbarSurface.BorderThickness = new Thickness(1); toolbarSurface.SetResourceReference(Border.BackgroundProperty, "CardBrush"); toolbarSurface.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush");
        toolbarSurface.SizeChanged+=(_,_)=>{root.MinHeight=Editing&&!UsesInspector?Math.Max(64,toolbarSurface.ActualHeight+16):64;};
        canvas.LeftWeight=leftWeight;canvas.RightWeight=rightWeight;body.Children.Add(canvas);
        columns.ColumnDefinitions.Add(new() { Width = new GridLength(leftWeight, GridUnitType.Star) }); columns.ColumnDefinitions.Add(new() { Width = new GridLength(14) }); columns.ColumnDefinitions.Add(new() { Width = new GridLength(rightWeight, GridUnitType.Star) });
        columns.Children.Add(left); Grid.SetColumn(right, 2); columns.Children.Add(right); 
        // Reserve the scrollbar gutter in normal and edit mode alike. Otherwise the
        // first growing card can create a scrollbar and unexpectedly shrink itself.
        scroll = new ScrollViewer { Template = BoardScrollTemplate, Content = body, Background = Brushes.Transparent, AllowDrop = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        root.Children.Add(scroll);root.Children.Add(placementGuides); toolsLayer.Children.Add(toolbarSurface); root.Children.Add(toolsLayer);
        foreach (var pair in new[] { (libraryPopup, library), (optionsPopup, options) }) {
            var frame = new Border { Child = new ScrollViewer { Content = pair.Item2, MaxHeight = 240, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }, Padding = new Thickness(10), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), MaxWidth = 480 };
            frame.SetResourceReference(Border.BackgroundProperty, "CardBrush"); frame.SetResourceReference(Border.BorderBrushProperty, "CardBorderBrush"); pair.Item1.Child = frame; root.Children.Add(pair.Item1);
            pair.Item1.Placement=PlacementMode.Custom;
            pair.Item1.CustomPopupPlacementCallback=(popupSize,targetSize,offset)=>{
                double targetX=(pair.Item1.PlacementTarget as FrameworkElement)?.TranslatePoint(new Point(),root).X??0;
                double x=Math.Clamp(targetX+targetSize.Width-popupSize.Width,0,Math.Max(0,root.ActualWidth-popupSize.Width))-targetX;
                return new[]{new CustomPopupPlacement(new Point(x,-popupSize.Height),PopupPrimaryAxis.Vertical),new CustomPopupPlacement(new Point(x,targetSize.Height),PopupPrimaryAxis.Vertical)};
            };
        }
        Content = new AdornerDecorator { Child = root };
        foreach (var card in cards) AddTile(card);
        void PreviewBlockDrag(object sender,DragEventArgs e) {
            var payload = EditTile.Read(e, this); if (payload == null || !Editing || active != null) return;
            e.Effects = DragDropEffects.Move; e.Handled = true;
            AutoScroll(e); PreviewAt(payload.Id, DragPreview.PointerOn(body,e.GetPosition(body)));
        }
        scroll.PreviewDragEnter += PreviewBlockDrag;
        scroll.PreviewDragOver += PreviewBlockDrag;
        scroll.PreviewDrop += AcceptDrop;
        Loaded += (_, _) => { if(owner!=null)owner.PreviewKeyDown-=OwnerKeyDown;owner = Window.GetWindow(this); if (owner != null) owner.PreviewKeyDown += OwnerKeyDown; };
        Apply(saved); Unloaded += (_, _) => Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => {
            // Theme/template changes can deliver a queued Unloaded after a new visual tree is attached.
            if(PresentationSource.FromVisual(this)!=null)return;
            if(owner!=null)owner.PreviewKeyDown-=OwnerKeyDown;owner=null;if(Editing)Finish(false);
        }));
        PreviewMouseDown += (_, e) =>
        {
            if (!Editing || active == null) return;
            for (var node = e.OriginalSource as DependencyObject; node != null && node != this; node = node is Visual || node is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
                if (node is EditTile tile) {
                    if(tile.Editable)return;
                    for(var parent=VisualTreeHelper.GetParent(tile);parent!=null&&parent!=this;parent=VisualTreeHelper.GetParent(parent))
                        if(parent is EditTile {Editable:true})return;
                    e.Handled=true;return;
                }
        };
    }
    internal Action<CanvasLayout>? DefaultArrangement {get;set;}
    private void RestoreDefaults()
    {
        var defaults=new CanvasLayout();
        foreach(var card in cards){
            var previous=state.Blocks.FirstOrDefault(b=>b.Id==card.Id);
            // Optional cards carry user content. Resetting positions must not delete
            // an attachment, nor resurrect one explicitly removed in this session.
            if(card.Optional&&previous==null)continue;
            defaults.Blocks.Add(new CanvasBlock{Id=card.Id,Zone=card.Zone,
                Visible=card.Optional?previous!.Visible:card.Visible});
        }
        DefaultArrangement?.Invoke(defaults);
        Apply(defaults);
    }
    internal void Rearrange(Action<CanvasLayout> change)
    {
        if(!Editing||active!=null)return;
        BeginOperation();var copy=state.Copy();change(copy);Apply(copy);EndOperation();
    }
    internal void StyleOverlayCards()
    {
        canvas.OverlayBoard=true;
        foreach(var item in tiles){
            if(item.Key is "timer" or "music" or "image")continue;
            var t=item.Value;
            // Keep the outline outside layout. PositionedSnapshot already includes
            // the entire tile size, so adding a measured stroke would push its neighbours.
            t.CornerRadius=new CornerRadius(19);t.BorderThickness=new Thickness(0);t.SetResourceReference(BorderBrushProperty,"CardBorderBrush");
            t.SetResourceReference(BackgroundProperty,item.Key is "output" or "sound" or "volume"?"StudioOutputBrush":"CardBrush");
            // Padding belongs to the measured content. A resized card captures
            // this footprint once, including its insets, even after undo/restore.
            t.Element.Margin=new Thickness(15,12,15,12);
        }
        canvas.SizeChanged+=(_,_)=>UpdateMixerSurfaces();
        UpdateMixerSurfaces();
        canvas.InvalidateMeasure();
    }
    private void UpdateMixerSurfaces()
    {
        if(!canvas.OverlayBoard)return;
        foreach(var (id,tile) in tiles){
            if(id is not ("output" or "sound" or "volume" or "apps" or "voice"))continue;
            if(canvas.StudioColumns&&!Editing){
                tile.Background=Brushes.Transparent;tile.BorderBrush=Brushes.Transparent;
            }
            else{
                tile.SetResourceReference(BackgroundProperty,id is "output" or "sound" or "volume"?"StudioOutputBrush":"CardBrush");
                tile.SetResourceReference(BorderBrushProperty,"CardBorderBrush");
            }
        }
    }
    private void AddTile(CanvasCard card)
    {
        var tile = new EditTile(card.Element,this,card.Id,card.Name,()=>Hide(card.Id),card.Inside.Count>0||card.Options!=null?()=>Enter(card.Id):null,card.Resizable?()=>{}:null){Margin=new Thickness(0,0,0,10),AllowDrop=true,InlineActions=true,InsideLabel=card.InsideLabel,IsContainer=card.Inside.Count>0,HasOptions=card.Options!=null};
        if(card.Inside.Count>0)tile.OpenChildren=()=>OpenLevel(card.Id);
        tile.Selected+=SelectElement;
        tile.ToolTip = card.Name + " · ⠿ — переместить · края и углы — изменить размер";
        tile.DragStarted+=()=>{BeginOperation();BeginDrag();};
        tile.ResizeStarted+=BeginBlockResize;tile.ResizeFinished+=accepted=>{CompletePlacement(accepted);if(accepted)EndOperation();else CancelOperation();};
        tile.MoveByKeyboard+=delta=>MoveBlockByKeyboard(card.Id,delta);
        tile.Nudge+=delta=>NudgeBlock(card.Id,delta);
        tile.SizeChangedByUser+=size=>ResizeBlock(card.Id,size);
        tile.DragFinished+=accepted=>{if(!accepted&&dragOriginal!=null)SetPreview(dragOriginal);CompletePlacement(accepted);dragOriginal=null;dragSlots.Clear();EndOperation();};
        tiles[card.Id]=tile;
        foreach(var group in card.AllGroups) { group.EnterRequested=(name,groups)=>{path.Push((name,groups));Render();ModeChanged?.Invoke();}; group.OptionsRequested=ShowOptions; group.SelectionRequested=SelectElement;group.OperationStarting=BeginOperation;group.OperationFinished=EndOperation;group.OperationCanceled=CancelOperation;group.DragSessionStarted=BeginElementDrag;group.DragSessionFinished=FinishElementDrag;group.DragPreviewRequested=PreviewElement; }
    }
    public void ReplaceCards(string prefix,IEnumerable<CanvasCard> replacements)
    {
        if(Editing)Finish(false);
        foreach(var card in cards.Where(c=>c.Id.StartsWith(prefix,StringComparison.Ordinal)).ToArray()) {
            var tile=tiles[card.Id]; if(tile.Parent is Panel parent)parent.Children.Remove(tile);tile.Detach();tiles.Remove(card.Id);cards.Remove(card);
        }
        foreach(var card in replacements){CanvasParts.Enrich(card);cards.Add(card);AddTile(card);}
        Apply(state);
    }
    private void ShowOptions(FrameworkElement value) {
        options.Children.Clear(); options.Children.Add(value);
        if (UsesInspector) { inspectorDetail = "options"; RenderInspector(); return; }
        inlineLibrary.Visibility=Visibility.Collapsed;libraryPopup.IsOpen=false;optionsPopup.IsOpen=true;
    }
    private void OwnerKeyDown(object sender, KeyEventArgs e) { if(Editing && e.Key==Key.Escape && EditTile.CancelActiveResize()){e.Handled=true;return;} if(Editing && e.Key==Key.Z && Keyboard.Modifiers==ModifierKeys.Control && e.OriginalSource is not TextBoxBase){Undo();e.Handled=true;return;} if (e.Key != Key.Escape || !Editing || e.Handled || DragPreview.Active) return; e.Handled = true; if (CloseSelectionList() || CloseFlyouts()) return; if (active != null) Back(); else Finish(false); }
    public void Apply(CanvasLayout? value)
    {
        state = (value ?? new()).Copy(); state.Blocks = state.Blocks.Where(x => x != null).DistinctBy(x => x.Id).ToList();
        foreach (var card in cards.Where(c=>!c.Optional)) if (!state.Blocks.Any(x => x.Id == card.Id)) state.Blocks.Add(new() { Id = card.Id, Zone = card.Zone, Visible = card.Visible });
        foreach (var block in state.Blocks) block.Zone = Math.Clamp(block.Zone, 0, 2);
        var groups=AllGroups.Distinct().ToArray();
        foreach(var group in groups)group.ConfigureTransfers(groups,state.ElementHosts);
        foreach(var group in groups)group.ReleaseForReparent();
        foreach (var group in groups) { state.Elements.TryGetValue(group.Id, out var valueList); group.Apply(valueList); state.Elements[group.Id] = group.Snapshot(); }
        Render();
    }
    public void Begin() {
        if (Editing) { inspectorWindow?.Activate(); return; }
        original = state.Copy(); undo.Clear(); operationBefore=null; Editing = true; active = null; path.Clear();
        inspectorAppearance = false; inspectorDetail = "";
        Render(); if (UsesInspector) OpenInspector(); ModeChanged?.Invoke();
    }
    public void Finish(bool save)
    {
        if (!Editing) return; Editing = false; CloseInspector(); CloseFlyouts(); active = null; path.Clear(); dragOriginal = null; dragSlots.Clear();
        CompletePlacement(save);
        foreach (var group in AllGroups) group.SetEditing(null);
        if (!save) Apply(original); else Render(); Finished?.Invoke(save); ModeChanged?.Invoke();
    }
    public void Enter(string id) { if (!Editing) return; var card=cards.FirstOrDefault(c=>c.Id==id);if(card?.Options!=null)ShowOptions(card.Options);else if(tiles.TryGetValue(id,out var tile))SelectElement(tile); }
    private void OpenLevel(string id)
    {
        if(!Editing||!InlineEditor)return;
        active=id;path.Clear();Render();ModeChanged?.Invoke();
    }
    public void Back() { if(path.Count>0)path.Pop();else active=null; Render(); ModeChanged?.Invoke(); }
    private void Hide(string id) { BeginOperation();state.Blocks.First(x => x.Id == id).Visible = false; Render();EndOperation(); }
    private void Render()
    {
        selectedElement?.SetSelected(false); selectedElement=null; inspectorDetail="";
        foreach (var group in AllGroups) group.SetEditing(Editing && (UsesInspector||ActiveGroups.Contains(group)) ? values => { state.Elements[group.Id] = values; RenderLibrary(); } : null);
        ArrangeBlocks(); RenderToolbar();
    }
    private void ArrangeBlocks()
    {
        canvas.Children.Clear();canvas.Layout=state;canvas.SingleColumn=SingleColumn;UpdateMixerSurfaces();
        foreach(var block in state.Blocks) {
            if(!tiles.TryGetValue(block.Id,out var tile))continue;
            tile.SetSize(block.Size);tile.Visibility=block.Visible?Visibility.Visible:Visibility.Collapsed;tile.SetEditing(Editing&&(UsesInspector||active==null));tile.Dim(Editing&&!UsesInspector&&active!=null&&active!=block.Id);canvas.Children.Add(tile);
        }
        PrepareRestoredCards();
    }

    internal void ShowDragTools(bool dragging) { if (dragging) CloseFlyouts(); toolbarSurface.Visibility = Editing && (UsesInspector || !dragging) ? Visibility.Visible : Visibility.Collapsed; }
    internal bool CloseFlyouts() { if (UsesInspector && inspectorDetail.Length>0) { inspectorDetail=""; RenderInspector(); return true; } bool open = inlineLibrary.Visibility==Visibility.Visible || libraryPopup.IsOpen || optionsPopup.IsOpen || currentMenu?.IsOpen == true; inlineLibrary.Visibility=Visibility.Collapsed; libraryPopup.IsOpen = optionsPopup.IsOpen = false; if (currentMenu != null) currentMenu.IsOpen = false; return open; }
    private void RenderToolbar()
    {
        if (UsesInspector) { RenderInspector(); return; }
        CloseFlyouts(); toolbar.Children.Clear(); toolbarSurface.Visibility = Editing ? Visibility.Visible : Visibility.Collapsed;root.MinHeight=Editing&&!UsesInspector?Math.Max(64,toolbarSurface.ActualHeight+16):64; if (!Editing) return;
        var current = cards.FirstOrDefault(x => x.Id == active);
        var actions = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var grip = Text("⠿"); grip.FontSize = 18; grip.Margin = new Thickness(4, 0, 8, 0); grip.Cursor = Cursors.SizeAll; grip.ToolTip = "Перетащить панель редактора";
        toolsLayer.MakeDraggable(grip); actions.Children.Add(grip);
        if (current != null) actions.Children.Add(Button(path.Count>0?"← Назад":"← Все блоки", Back, path.Count>0 ? "На уровень выше · Esc" : "Ко всем блокам · Esc"));
        string fullPath=current == null ? "Все блоки" : "Внутри · " + current.Name + string.Concat(path.Reverse().Select(p=>" › "+p.Name));
        var heading = Text(path.Count>0 ? "Внутри · "+path.Peek().Name : fullPath); heading.FontWeight = FontWeights.SemiBold; heading.MaxWidth = 230; heading.TextWrapping=TextWrapping.NoWrap;heading.TextTrimming=TextTrimming.CharacterEllipsis;heading.ToolTip=fullPath;heading.Margin = new Thickness(0, 0, 10, 0); actions.Children.Add(heading);
        addButton = Button("＋ Скрытые", () => { RenderLibrary(); optionsPopup.IsOpen = false; inlineLibrary.Visibility=inlineLibrary.Visibility==Visibility.Visible?Visibility.Collapsed:Visibility.Visible; }, current == null ? "Вернуть скрытые блоки" : "Вернуть скрытые элементы"); actions.Children.Add(addButton);
        actions.Children.Add(Button("Шаг назад",Undo,"Отменить последнее изменение · Ctrl + Z"));
        var done = Button("Сохранить", () => Finish(true)); done.SetResourceReference(StyleProperty, "AccentButton"); actions.Children.Add(done);
        actions.Children.Add(Button("Отмена", () => Finish(false), "Отменить изменения"));
        if(current==null && Appearance!=null)actions.Children.Add(Button("Оформление",()=>ShowOptions(Appearance),"Прозрачность, масштаб и положение оверлея"));
        var more = Button("⋯", () => { }); more.ToolTip = AddActions.Count==0?"Другие действия":"Добавить заметку или картинку, вернуть исходный вид";
        var menu = new ContextMenu { Template = MenuTemplate }; menu.SetResourceReference(Control.BackgroundProperty, "CardBrush"); menu.SetResourceReference(Control.ForegroundProperty, "TextBrush"); menu.SetResourceReference(Control.BorderBrushProperty, "CardBorderBrush");
        if (current == null && Appearance != null) { var appearance = new MenuItem { Header = "Внешний вид оверлея" }; appearance.Click += (_, _) => ShowOptions(Appearance); menu.Items.Add(appearance); }
        if(current==null)foreach(var action in AddActions.Where(a=>a.Label.StartsWith("＋"))){
            var entry=new MenuItem{Header=action.Label};entry.Click+=(_,_)=>action.Add();menu.Items.Add(entry);
        }
        var reset = new MenuItem { Header = "Исходное расположение" }; reset.Click += (_, _) => { BeginOperation(); if (active == null) RestoreDefaults(); else { foreach (var g in ActiveGroups.SelectMany(g=>g.AllGroups)) { g.Apply(null); state.Elements[g.Id] = g.Snapshot(); } Render(); }EndOperation(); }; menu.Items.Add(reset);
        foreach (MenuItem item in menu.Items) item.Template = MenuItemTemplate;
        currentMenu = menu; more.AddHandler(System.Windows.Controls.Button.ClickEvent, new RoutedEventHandler((_, _) => { menu.PlacementTarget = more; menu.IsOpen = true; }), true); actions.Children.Add(more);
        actions.Children.Add(Button("↕",toolsLayer.SwitchEdge,"Переместить панель вверх или вниз"));
        toolbar.Children.Add(actions);
        if(inlineLibrary.Content==null){
            ((ScrollViewer)((Border)libraryPopup.Child).Child).Content=null;
            inlineLibrary.Content=library;
        }
        toolbar.Children.Add(inlineLibrary);
        toolbar.Children.Add(selectionTools); RenderSelectionTools();
        libraryPopup.PlacementTarget = addButton; optionsPopup.PlacementTarget = more; RenderLibrary();
        options.Children.Clear();
        if(current==null&&AddActions.Count>0)foreach(var action in AddActions.Where(a=>!a.Label.StartsWith("＋"))){
            var actionButton=Button(action.Label,action.Add);actions.Children.Add(actionButton);
        }

    }
    private void SelectElement(EditTile tile)
    {
        if(!Editing || !tile.Editable)return;
        CloseFlyouts(); inspectorAppearance=false; selectedElement?.SetSelected(false); selectedElement=tile;tile.SetSelected(true); if(UsesInspector)RenderInspector();else RenderSelectionTools();
    }
    private void RenderSelectionTools()
    {
        selectionTools.Children.Clear();
        if(selectedElement?.Visibility != Visibility.Visible || !selectedElement.Editable) { selectedElement?.SetSelected(false); selectedElement=null; }
        var title=Text(selectedElement == null ? (active==null ? "Выберите блок или перетащите его" : "Выберите элемент или перетащите его") : selectedElement.Title);
        title.MaxWidth=290;title.TextTrimming=TextTrimming.CharacterEllipsis;title.ToolTip=title.Text;title.Margin=new Thickness(0,0,8,0);selectionTools.Children.Add(title);
        if(selectedElement != null){
            var chosen=selectedElement;
            foreach(var (label,x,y,tip) in new[]{("←",-1,0,"Сдвинуть влево"),("↑",0,-1,"Сдвинуть вверх"),("↓",0,1,"Сдвинуть вниз"),("→",1,0,"Сдвинуть вправо")}){
                if(active!=null&&x!=0)continue;
                selectionTools.Children.Add(Button(label,()=>chosen.Step(x,y),tip));
            }
            selectionTools.Children.Add(chosen.ContextActions());
        }
    }
    private void RenderLibrary(int? destination = null)
    {
        if (UsesInspector) { if(selectedElement?.Visibility != Visibility.Visible)selectedElement=null; RenderInspector(); return; }
        if(selectedElement != null && selectedElement.Visibility != Visibility.Visible)RenderSelectionTools();
        library.Children.Clear(); var catalog = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) }; library.Children.Add(catalog); int count = 0;
        if (active == null) { foreach (var block in state.Blocks.Where(x => !x.Visible && tiles.ContainsKey(x.Id))) { count++; var card = cards.First(x => x.Id == block.Id); catalog.Children.Add(Button("＋ " + card.Name, () => { BeginOperation();block.Visible = true; if (destination.HasValue) block.Zone = destination.Value; Render();EndOperation(); tiles[block.Id].BringIntoView(); })); } }
        else foreach (var group in ActiveGroups) foreach (var item in group.Snapshot().Where(x => !x.Visible)) { count++; string id = item.Id; catalog.Children.Add(Button("＋ " + group.NameFor(id), () => { BeginOperation();var values = group.Snapshot(); values.First(x => x.Id == id).Visible = true; group.Apply(values); state.Elements[group.Id] = group.Snapshot(); RenderLibrary();EndOperation();inlineLibrary.Visibility=Visibility.Collapsed; libraryPopup.IsOpen = false; })); }
        if (addButton != null) addButton.Content = count > 0 ? $"＋ Скрытые · {count}" : "＋ Скрытые";
        if (count == 0) catalog.Children.Add(Text("Все доступные элементы уже на месте. Скрытые появятся здесь."));
    }
    private StackPanel Zone(int zone) => zone == 0 ? full : zone == 1 ? left : right;
    private void SortVisiblePositions(CanvasLayout value)
    {
        var positions=dragSlots.Count>0?dragSlots:tiles.Where(p=>p.Value.IsVisible).ToDictionary(p=>p.Key,p=>new Rect(p.Value.TranslatePoint(new Point(),body),p.Value.RenderSize));
        value.Blocks=value.Blocks.OrderBy(b=>b.Visible&&positions.TryGetValue(b.Id,out var r)?Math.Round(r.Top/8):double.MaxValue).ThenBy(b=>b.Visible&&positions.TryGetValue(b.Id,out var r)?r.Left:double.MaxValue).ToList();
    }
    private void EnableFlow()
    {
        if(state.Flow)return;SortVisiblePositions(state);state.Flow=true;canvas.Layout=state;
    }
    private void PreviewMove(string id, string? target, int zone, bool after)
    {
        PreviewFromBaseline(id, target, zone, after, false);
    }
    private void BeginDrag()
    {
        dragOriginal = state.Copy(); dragWidth = scroll.ActualWidth;
        dragSlots = state.Blocks.Where(b => b.Visible && tiles.ContainsKey(b.Id) && tiles[b.Id].HasLayoutContent && tiles[b.Id].ActualHeight > 1)
            .ToDictionary(b => b.Id, b => new Rect(tiles[b.Id].TranslatePoint(new Point(), body), tiles[b.Id].RenderSize));
        if(!SingleColumn&&(!InlineEditor||HasPositions||state.Flow))placementBaseline=PositionedSnapshot();
    }
    // Resolve against the positions at grab time, never the positions created by a
    // previous preview. A stationary pointer therefore cannot undo its own move.
    private void PreviewAt(string id, Point at)
    {
        if (dragOriginal == null) return;
        if(!SingleColumn && (!InlineEditor||dragOriginal.DesignWidth>0||dragOriginal.Flow)){PreviewPosition(id,at);return;}
        if(!SingleColumn){
            var slots=dragSlots.Where(p=>p.Value.Width>0&&p.Value.Height>0).ToArray();
            if(slots.Length==0)return;
            var over=slots.MinBy(pair=>{
                var r=pair.Value;
                return (at-new Point(Math.Clamp(at.X,r.Left,r.Right),Math.Clamp(at.Y,r.Top,r.Bottom))).LengthSquared;
            });
            if(over.Key==id){SetPreview(dragOriginal.Copy());return;}
            // Swap the two slots. Other columns remain populated and keep their
            // relative order. No authored coordinates or pixel sizes are introduced.
            SwapSlots(dragOriginal,id,over.Key);return;
        }
        var hit=dragSlots.OrderBy(x=>{var r=x.Value;return(new Point(Math.Clamp(at.X,r.Left,r.Right),Math.Clamp(at.Y,r.Top,r.Bottom))-at).LengthSquared;}).FirstOrDefault();
        if(hit.Key==null)return;
        if(hit.Key==id){SetPreview(dragOriginal.Copy());return;}
        var target=dragOriginal.Blocks.First(b=>b.Id==hit.Key);
        var ordered=dragOriginal.Copy();if(!ordered.Flow)SortVisiblePositions(ordered);
        bool after=ordered.Blocks.FindIndex(b=>b.Id==hit.Key)>ordered.Blocks.FindIndex(b=>b.Id==id);
        PreviewFromBaseline(id,hit.Key,target.Zone,after,false);
    }

    private void SwapSlots(CanvasLayout source,string first,string second)
    {
        var next=source.Copy();int a=next.Blocks.FindIndex(b=>b.Id==first),b=next.Blocks.FindIndex(x=>x.Id==second);
        if(a<0||b<0||a==b)return;
        var one=next.Blocks[a];var two=next.Blocks[b];
        (one.Zone,two.Zone)=(two.Zone,one.Zone);
        (next.Blocks[a],next.Blocks[b])=(two,one);
        SetPreview(next);
    }
    private void MoveSlot(string id,Vector delta)
    {
        var tile=tiles[id];
        var center=tile.TranslatePoint(new Point(tile.ActualWidth/2,tile.ActualHeight/2),body);
        var candidates=tiles.Where(p=>p.Key!=id&&p.Value.Visibility==Visibility.Visible&&p.Value.HasLayoutContent&&p.Value.ActualHeight>1)
            .Select(p=>(p.Key,d:p.Value.TranslatePoint(new Point(p.Value.ActualWidth/2,p.Value.ActualHeight/2),body)-center))
            .Where(item=>Vector.Multiply(delta,item.d)>0&&
                (delta.X!=0?Math.Abs(item.d.X)>canvas.ActualWidth*.25:Math.Abs(item.d.Y)>24))
            .OrderBy(item=>Math.Abs(item.d.X)*(delta.X!=0?1:3)+Math.Abs(item.d.Y)*(delta.Y!=0?1:3)).ToArray();
        if(candidates.Length==0)return;
        BeginOperation();SwapSlots(state,id,candidates[0].Key);EndOperation();tile.Focus();tile.BringIntoView();
    }
    private void PreviewFromBaseline(string id, string? target, int zone, bool after, bool swap)
    {
        var next = (dragOriginal ?? state).Copy();
        if(!next.Flow)SortVisiblePositions(next);
        int sourceIndex = next.Blocks.FindIndex(b => b.Id == id), targetIndex = next.Blocks.FindIndex(b => b.Id == target);
        if (sourceIndex < 0 || id == target) return;
        var moving = next.Blocks[sourceIndex];
        next.Flow=true;
        if (swap && targetIndex >= 0) {
            var other = next.Blocks[targetIndex];
            (moving.Zone, other.Zone) = (other.Zone, moving.Zone);
            (next.Blocks[sourceIndex], next.Blocks[targetIndex]) = (other, moving);
        } else {
            next.Blocks.RemoveAt(sourceIndex); if(SingleColumn)moving.Zone=1;
            int index = target == null ? next.Blocks.FindLastIndex(b => b.Zone == zone) + 1 : next.Blocks.FindIndex(b => b.Id == target) + (after ? 1 : 0);
            next.Blocks.Insert(Math.Clamp(index, 0, next.Blocks.Count), moving);
        }
        SetPreview(next);
    }
    private void SetPreview(CanvasLayout next)
    {
        if (System.Text.Json.JsonSerializer.Serialize(state)==System.Text.Json.JsonSerializer.Serialize(next)) return;
        state = next;canvas.MovingId=null; ArrangeBlocks(); DragPreview.Refresh();
    }
    private void AcceptDrop(object sender, DragEventArgs e) { var payload=EditTile.Read(e,this);if (!Editing || active != null || payload == null) return; PreviewAt(payload.Id,DragPreview.PointerOn(body,e.GetPosition(body)));e.Effects = DragDropEffects.Move; e.Handled = true; }
    private void AutoScroll(DragEventArgs e) { var point = DragPreview.PointerOn(scroll,e.GetPosition(scroll)); if (point.Y < 40) scroll.ScrollToVerticalOffset(scroll.VerticalOffset - 12); else if (point.Y > scroll.ActualHeight - 40) scroll.ScrollToVerticalOffset(scroll.VerticalOffset + 12); }
    public static TextBlock Text(string value) { var text = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }; text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush"); return text; }
    public static Button Button(string text, Action action, string? tip = null) { var b = new Button { Content = text, ToolTip = tip, Padding = new Thickness(9, 6, 9, 6), Margin = new Thickness(2), MinHeight = 28 }; b.SetResourceReference(StyleProperty, "GhostButton"); b.Click += (_, e) => { e.Handled = true; action(); }; return b; }
}

