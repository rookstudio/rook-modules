using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Re.Product;
using Rook.Desktop.Sdk;

namespace Re.Module.Proton.Desktop;

internal sealed partial class ProtonView : UserControl
{
    private readonly DesktopSurfaceContext _context;
    private readonly BrowserState _state;
    private readonly ProtonNavigationStatus _status = new();
    private readonly Dictionary<string, IReadOnlyList<SurfaceItem>> _sections;
    private IReadOnlyList<SurfaceItem> _games = [];
    private IReadOnlyList<SurfaceItem> _tools = [];
    private IReadOnlyList<SurfaceItem> _offers = [];
    private ILookup<string?, SurfaceItem> _usage = null!;
    private bool _syncingQuery;

    public bool CanEditGames => _context.RequestForm is not null;

    internal ProtonView(DesktopSurfaceContext context, BrowserState state)
    {
        _context = context;
        _state = state;
        _sections = context.Surface.Sections.ToDictionary(s => s.Id, s => s.Items, StringComparer.Ordinal);
        InitializeComponent();
        DataContext = _status;
        Heading.Text = context.Surface.Title;
        Page.Classes.Set("noFormHost", _context.RequestForm is null);
        Reload.Click += async (_, _) => await RefreshAsync();
        Rook.IsEnabled = _sections.ContainsKey("proton.rook.tools");
        if (!Rook.IsEnabled) ToolTip.SetTip(Rook, "Local runners require the local library module.");
        Steam.Click += (_, _) => ChangeTarget(false);
        Rook.Click += (_, _) => ChangeTarget(true);
        Tools.Click += (_, _) => ChangeTab(Tab.Tools);
        Updates.Click += (_, _) => ChangeTab(Tab.Updates);
        Games.Click += (_, _) => ChangeTab(Tab.Games);
        Reset.Click += (_, _) => ClearFilters();
        ClearTool.Click += (_, _) => ClearGameTool();
        Query.Text = ActiveQuery;
        Query.TextChanged += (_, _) =>
        {
            if (_syncingQuery) return;
            var term = Query.Text?.Trim() ?? "";
            if (_state.Tab == Tab.Games)
            {
                if (_state.GameQuery == term) return;
                _state.GameQuery = term;
            }
            else
            {
                if (_state.Query == term) return;
                _state.Query = term;
            }
            Populate();
        };
        SelectTarget(Rook.IsEnabled && (state.Rook ?? !_sections.ContainsKey("proton.games.steam")));
    }

    private string ActiveQuery => _state.Tab == Tab.Games ? _state.GameQuery : _state.Query;

    private void LoadQueryText()
    {
        _syncingQuery = true;
        try
        {
            var query = ActiveQuery;
            if (!string.Equals(Query.Text ?? "", query, StringComparison.Ordinal)) Query.Text = query;
        }
        finally
        {
            _syncingQuery = false;
        }
    }

    private void Resize(object? sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        Page.Classes.Set("compact", width < 820);
        Page.Classes.Set("narrow", width < 760);
    }

    private void ChangeTarget(bool rook)
    {
        if (_state.Rook == rook) return;
        _state.ToolId = _state.Channel = null;
        _state.InstalledOnly = false;
        _state.Expanded.Clear();
        _state.Query = "";
        _state.GameQuery = "";
        LoadQueryText();
        SelectTarget(rook);
    }

    private void SelectTarget(bool rook)
    {
        _state.Rook = rook;
        Steam.Classes.Set("current", !rook);
        Rook.Classes.Set("current", rook);
        ToolTip.SetTip(Heading, rook ? "Wine and Proton runners for local profiles" : "Compatibility tools for Steam games");
        _tools = _sections.GetValueOrDefault(rook ? "proton.rook.tools" : "proton.tools") ?? [];
        _offers = _sections.GetValueOrDefault(rook ? "proton.rook.offers" : "proton.offers") ?? [];
        _games = _sections.GetValueOrDefault(rook ? "proton.games.rook" : "proton.games.steam") ?? [];
        _usage = _games.ToLookup(g => g.RelatedItemId, StringComparer.Ordinal);
        if (_state.ToolId is not null && !_usage.Contains(_state.ToolId)) _state.ToolId = null;
        Populate(resetScroll: true);
    }

    private void ChangeTab(Tab tab, string? tool = null, bool clearGameQuery = false)
    {
        var changed = _state.Tab != tab || _state.ToolId != tool;
        if (!changed && !clearGameQuery) return;
        _state.Tab = tab;
        _state.ToolId = tool;
        if (clearGameQuery) _state.GameQuery = "";
        LoadQueryText();
        Populate(resetScroll: changed);
    }

    private void ClearQueries()
    {
        _state.Query = "";
        _state.GameQuery = "";
        LoadQueryText();
    }

    private void ClearFilters()
    {
        _state.Channel = _state.ToolId = null;
        _state.InstalledOnly = false;
        ClearQueries();
        Populate(resetScroll: true);
    }

    private void ClearGameTool()
    {
        if (_state.ToolId is null) return;
        _state.ToolId = null;
        Populate();
    }

    private void FilterClick(object? sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        menu.Items.Add(DesktopMenu.Item("Installed only", () =>
        {
            _state.InstalledOnly = !_state.InstalledOnly;
            Populate();
        }, selected: _state.InstalledOnly));
        menu.Items.Add(new Separator());
        menu.Items.Add(DesktopMenu.Item("All channels", () => SetChannel(null), selected: _state.Channel == null));
        foreach (var channel in _offers.Select(i => i.Package?.Channel).OfType<string>().Distinct(StringComparer.Ordinal))
            menu.Items.Add(DesktopMenu.Item(BuildRow.ChannelName(channel), () => SetChannel(channel), selected: _state.Channel == channel));
        DesktopMenu.Show(menu, Filter);
        void SetChannel(string? channel) { _state.Channel = channel; Populate(); }
    }

    private void ShowGames(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BuildRow row }) ChangeTab(Tab.Games, row.Item.Id, clearGameQuery: true);
    }

    private void EditGame(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SurfaceItem { Form: not null } item } && _context.RequestForm is { } requestForm)
            requestForm(item.Id);
    }

    private void RequestInstall(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BuildRow { CanInstall: true } row }) _context.RequestInstall(row.Item.Id);
    }

    private void RequestRemove(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: BuildRow { CanRemove: true } row }) _context.RequestRemove?.Invoke(row.Item.Id);
    }

    private async void OpenLink(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string link } || TopLevel.GetTopLevel(this) is not { } top) return;
        try
        {
            LinkError.IsVisible = !await top.Launcher.LaunchUriAsync(new Uri(link));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            LinkError.IsVisible = true;
        }
        if (LinkError.IsVisible) LinkError.Text = $"Could not open the browser. {link}";
    }

    private void SaveExpansion(string provider, bool expanded)
    {
        if (expanded) _state.Expanded.Add(provider);
        else _state.Expanded.Remove(provider);
    }

    private async Task RefreshAsync()
    {
        if (_context.RefreshAsync is not { } refresh)
        {
            _context.Refresh();
            return;
        }
        _status.IsBusy = true;
        try
        {
            await refresh().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
        }
        finally
        {
            _status.IsBusy = false;
        }
    }

    private void Populate(bool resetScroll = false)
    {
        var tools = _state.Tab == Tab.Tools;
        var updates = _state.Tab == Tab.Updates;
        var games = _state.Tab == Tab.Games;
        Tools.IsActive = tools;
        Updates.IsActive = updates;
        Games.IsActive = games;
        var updatesCount = _offers.Count(i => i.Package is { Compatible: true, Installed: false, UpdateFrom: not null });
        Updates.Count = updatesCount.ToString(CultureInfo.CurrentCulture);
        _status.Badge = updatesCount > 0 ? updatesCount.ToString(CultureInfo.InvariantCulture) : null;
        Games.Count = _games.Count.ToString(CultureInfo.CurrentCulture);
        Filter.IsVisible = tools;
        var filtered = tools && (_state.InstalledOnly || _state.Channel != null);
        Filter.Classes.Set("filtered", filtered);
        Query.PlaceholderText = games ? "Find a game or tool" : "Find a tool or version";
        GameTable.IsVisible = games;
        Rows.IsVisible = !games;
        ClearTool.IsVisible = games && _state.ToolId != null;
        if (ClearTool.IsVisible) FilteredTool.Text = _tools.FirstOrDefault(t => t.Id == _state.ToolId)?.Title;
        var term = ActiveQuery;
        bool Matches(SurfaceItem i) => term.Length == 0 || i.Title.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            i.Subtitle?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
            i.Package?.Version.Contains(term, StringComparison.OrdinalIgnoreCase) == true;
        int count;
        if (games)
        {
            var source = _state.ToolId == null ? _games : _usage[_state.ToolId];
            var matches = source.Where(Matches).ToArray();
            GameRows.ItemsSource = matches;
            Rows.ItemsSource = null;
            count = matches.Length;
        }
        else
        {
            var families = new List<ToolFamily>();
            var installed = _tools.Where(t => t.Package is not null);
            var available = _offers.Where(i => i.Package is { Installed: false });
            var entries = updates ? available.Where(i => i.Package is { Compatible: true, UpdateFrom: not null }) :
                _state.InstalledOnly ? installed : installed.Concat(available);
            foreach (var group in entries.GroupBy(i => i.Package?.Provider ?? "custom", StringComparer.Ordinal))
            {
                var project = Project.For(group.Key);
                var all = project.Name.Contains(term, StringComparison.OrdinalIgnoreCase);
                var builds = group.Where(i => (!tools || _state.Channel == null || i.Package?.Channel == _state.Channel) && (all || Matches(i)))
                    .Select(i => new BuildRow(i, project, _usage[i.Id].Count())).ToArray();
                if (builds.Length == 0) continue;
                families.Add(new ToolFamily(group.Key, project, builds,
                    updates || !all || _state.Expanded.Contains(group.Key), SaveExpansion));
            }
            Rows.ItemsSource = families;
            GameRows.ItemsSource = null;
            count = families.Count;
        }
        var notice = _offers.FirstOrDefault(i => i.Package == null);
        Notice.IsVisible = !games && (notice != null || updates && count > 0);
        Notice.Text = notice?.Subtitle ?? notice?.Title ?? "Updates install alongside existing versions. Games keep their current tool.";
        if (resetScroll) Scroll.ScrollToHome();
        Empty.IsVisible = count == 0;
        if (!Empty.IsVisible) return;
        var searching = filtered || term.Length > 0;
        Reset.IsVisible = searching;
        EmptyTitle.Text = searching ? "No matches" : games ? "No games found" : updates ? "No updates available" : "No tools found";
        EmptyDetail.Text = searching ? "Try a different name or clear the filters." : games ?
            (_state.Rook == true ? "Games with local launch profiles appear here." : "Games from your local Steam library appear here.") :
            updates ? "Updates are checked against the pinned builds for this destination." : "Refresh to scan for compatibility tools.";
    }
}

/// <summary>Sidebar badge and activity for the Proton tools surface; bound to the view's
/// DataContext so the host can mirror updates on the existing navigation link.</summary>
internal sealed class ProtonNavigationStatus : IDesktopNavigationStatus
{
    private object? _badge;
    private bool _isBusy;

    /// <inheritdoc />
    public object? Badge
    {
        get => _badge;
        set
        {
            if (Equals(_badge, value))
                return;
            _badge = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public bool IsBusy
    {
        get => _isBusy;
        set
        {
            if (_isBusy == value)
                return;
            _isBusy = value;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public event EventHandler? Changed;
}
