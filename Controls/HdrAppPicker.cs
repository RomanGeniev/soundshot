using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using GraphiteCompanion.Services;
using Microsoft.Win32;

namespace GraphiteCompanion.Controls;

internal partial class HdrAppPicker : Window
{
    internal sealed class Row : INotifyPropertyChanged
    {
        public HdrProgram Program { get; private set; }
        public bool Legacy { get; }
        private bool chosen;
        public bool Chosen
        {
            get => chosen;
            set { if (chosen != value) { chosen=value; PropertyChanged?.Invoke(this,new(nameof(Chosen))); } }
        }
        public Row(HdrProgram program, bool selected) { Program=program; chosen=selected; Legacy=selected && program.Path.Length==0; }
        public void Describe(HdrProgram item) { Program=item; PropertyChanged?.Invoke(this,new(nameof(Program))); }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly ObservableCollection<Row> rows = new();
    private readonly Dictionary<string,Row> byFile = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string,Row> byAlternate = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICollectionView view;
    private readonly CancellationTokenSource stop = new();
    private bool loading = true;
    private string? loadError;
    public IEnumerable<HdrProgram> Chosen => rows.Where(row => row.Chosen).Select(row => row.Legacy ? row.Program with {Path=""} : row.Program);

    internal HdrAppPicker(Window? owner, IEnumerable<HdrProgram> configured,
        Func<CancellationToken,IReadOnlyList<HdrProgram>>? discover = null)
    {
        InitializeComponent();
        Owner = owner;
        foreach (var app in configured) Merge(app,true);
        view=CollectionViewSource.GetDefaultView(rows);
        view.Filter = Matches;
        view.SortDescriptions.Add(new SortDescription("Program.Name",ListSortDirection.Ascending));
        Apps.ItemsSource=view;
        Loaded += async (_,_) =>
        {
            Search.Focus();
            try
            {
                IProgress<IReadOnlyList<HdrProgram>> progress = new Progress<IReadOnlyList<HdrProgram>>(batch =>
                {
                    if (stop.IsCancellationRequested) return;
                    foreach (var item in batch) Merge(item,false);
                    if (Search.Text.Trim().Length > 0) view.Refresh();
                    UpdateEmpty();
                });
                var apps = await Task.Run(() => discover != null ? discover(stop.Token) : HdrAppCatalog.Load(stop.Token,progress.Report));
                if (stop.IsCancellationRequested) return;
                foreach (var app in apps) Merge(app,false);
                view.Refresh();
            }
            catch (OperationCanceledException) { }
            catch (Exception) { loadError = "Не удалось прочитать каталог. Можно выбрать EXE вручную."; }
            finally { loading=false; if (!stop.IsCancellationRequested) UpdateEmpty(); }
        };
        Closed += (_,_) => stop.Cancel();
        UpdateEmpty();
    }

    private Row Merge(HdrProgram app, bool choose)
    {
        if (byAlternate.TryGetValue(app.RuleKey,out var group))
        {
            if (choose) group.Chosen = true;
            return group;
        }

        foreach (string alias in app.OtherPaths)
        {
            if (!byFile.Remove(alias,out var separate)) continue;
            choose |= separate.Chosen;
            rows.Remove(separate);
        }

        if (!byFile.TryGetValue(app.RuleKey,out var row))
        {
            if (app.Path.Length > 0 && byFile.Remove(app.File,out row)) row.Describe(app);
            else { row=new(app,choose); rows.Add(row); }
            byFile.Add(app.RuleKey,row);
        }
        else if (row.Program != app && (app.OtherPaths.Length > 0 || row.Program.OtherPaths.Length == 0))
            row.Describe(app);

        if (choose) row.Chosen=true;
        foreach (string path in row.Program.OtherPaths) byAlternate[path]=row;
        return row;
    }

    private bool Matches(object item)
    {
        var app=((Row)item).Program;
        string query=Search.Text.Trim();
        return app.Name.Contains(query,StringComparison.CurrentCultureIgnoreCase) || app.Details.Contains(query,StringComparison.OrdinalIgnoreCase);
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (view == null) return;
        view.Refresh();
        UpdateEmpty();
    }

    private void UpdateEmpty()
    {
        Empty.Text = loading ? "Ищем приложения…" : loadError ?? "Ничего не найдено. Можно выбрать EXE вручную.";
        Empty.Visibility = view.IsEmpty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Browse(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog { Filter="Приложения (*.exe)|*.exe", Multiselect=true };
        if (dialog.ShowDialog(this)!=true) return;
        Search.Clear();
        Row? last=null;
        foreach(var path in dialog.FileNames) last=Merge(HdrAppCatalog.FromFile(path),true);
        if(last!=null) Apps.ScrollIntoView(last);
        UpdateEmpty();
    }

    private void Accept(object sender,RoutedEventArgs e) => DialogResult=true;
}
