using System.ComponentModel;
using System.Globalization;
using Re.Product;
using Rook.Desktop.Sdk;

namespace Re.Module.Netplay.Desktop;

/// <summary>One selectable owned profile on an active host. The first entry is the explicit
/// "No profile" choice so a profile is never attached implicitly.</summary>
public sealed class PartyProfileRow
{
    /// <summary>The explicit deselection entry.</summary>
    public static PartyProfileRow None { get; } = new(string.Empty, "No profile", true);

    /// <summary>Creates a profile choice.</summary>
    public PartyProfileRow(string id, string name, bool isNone = false)
    {
        Id = id;
        Name = name;
        IsNone = isNone;
    }

    /// <summary>Owned profile id, or empty for the explicit no-profile entry.</summary>
    public string Id { get; }

    /// <summary>Display name from the Sharing profile exchange.</summary>
    public string Name { get; }

    /// <summary>Whether this row is the explicit no-profile entry.</summary>
    public bool IsNone { get; }

    /// <inheritdoc />
    public override string ToString() => Name;
}

/// <summary>One hostable game from the live surface snapshot.</summary>
public sealed class PartyGameRow
{
    internal PartyGameRow(string gameId, string title, string description, string hostItemId)
    {
        GameId = gameId;
        Title = title;
        Description = description;
        HostItemId = hostItemId;
    }

    /// <summary>Canonical game id from the host form row.</summary>
    public string GameId { get; }

    /// <summary>Display label for the game selector.</summary>
    public string Title { get; }

    /// <summary>Short description from the provider.</summary>
    public string Description { get; }

    /// <summary>Live item id passed only to the host's form review.</summary>
    public string HostItemId { get; }
}

/// <summary>One active or remembered netplay session shown on the play-first screen.</summary>
public sealed class PartySessionRow : INotifyPropertyChanged
{
    private PartyProfileRow _selectedProfile;
    private string? _copyFeedback;

    internal PartySessionRow(
        string sessionId,
        string gameId,
        string title,
        string role,
        string state,
        bool isLive,
        string statusText,
        string stopLabel,
        string? stopItemId,
        bool canStop,
        bool canCopyInvite,
        bool hasPlayers,
        string playersText,
        bool hasLatency,
        string latencyText,
        IReadOnlyList<PartyProfileRow> profiles)
    {
        SessionId = sessionId;
        GameId = gameId;
        Title = string.IsNullOrWhiteSpace(title) ? "Netplay" : title;
        Role = role;
        State = state;
        IsLive = isLive;
        IsHost = string.Equals(role, "Host", StringComparison.OrdinalIgnoreCase);
        StatusText = statusText;
        StopLabel = stopLabel;
        StopItemId = stopItemId;
        CanStop = canStop;
        CanCopyInvite = canCopyInvite;
        HasPlayers = hasPlayers;
        PlayersText = playersText;
        HasLatency = hasLatency;
        LatencyText = latencyText;
        Profiles = profiles;
        _selectedProfile = profiles.Count > 0 ? profiles[0] : PartyProfileRow.None;
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Session id from the provider.</summary>
    public string SessionId { get; }

    /// <summary>Game id recorded for this session.</summary>
    public string GameId { get; }

    /// <summary>Display game name.</summary>
    public string Title { get; }

    /// <summary>Host, Join, or Netplay.</summary>
    public string Role { get; }

    /// <summary>Human-readable state label (Running, Failed, Not running, Status unknown).</summary>
    public string State { get; }

    /// <summary>True only for a verified running session.</summary>
    public bool IsLive { get; }

    /// <summary>True for a host session.</summary>
    public bool IsHost { get; }

    /// <summary>Additional detail line (ports or local connect address) without repeating the
    /// state label; empty when the state label says everything.</summary>
    public string StatusText { get; }

    /// <summary>Review label for stopping or clearing the session.</summary>
    public string StopLabel { get; }

    /// <summary>Live snapshot item id for the existing stop/clear form.</summary>
    public string? StopItemId { get; }

    /// <summary>Whether the stop review is available.</summary>
    public bool CanStop { get; }

    /// <summary>Whether a live host invitation can be copied.</summary>
    public bool CanCopyInvite { get; }

    /// <summary>Whether player count is known.</summary>
    public bool HasPlayers { get; }

    /// <summary>Player count text when known.</summary>
    public string PlayersText { get; }

    /// <summary>Whether latency is known.</summary>
    public bool HasLatency { get; }

    /// <summary>Latency text when known.</summary>
    public string LatencyText { get; }

    /// <summary>Explicit no-profile entry followed by owned profiles for this game.</summary>
    public IReadOnlyList<PartyProfileRow> Profiles { get; }

    /// <summary>Whether owned profiles exist beyond the explicit no-profile entry.</summary>
    public bool HasProfiles => Profiles.Count > 1;

    /// <summary>Selected profile; defaults to the explicit no-profile entry.</summary>
    public PartyProfileRow SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            var next = value ?? PartyProfileRow.None;
            if (!Profiles.Any(profile => string.Equals(profile.Id, next.Id, StringComparison.Ordinal)))
                next = PartyProfileRow.None;
            if (string.Equals(_selectedProfile.Id, next.Id, StringComparison.Ordinal))
                return;
            _selectedProfile = next;
            OnPropertyChanged(nameof(SelectedProfile));
            OnPropertyChanged(nameof(CopyInviteLabel));
        }
    }

    /// <summary>Copy label reflecting whether a profile is selected.</summary>
    public string CopyInviteLabel => SelectedProfile.IsNone
        ? "Copy invitation"
        : "Copy invitation with profile";

    /// <summary>Stops or clears this session through its reviewed form.</summary>
    public RelayCommand? StopCommand { get; internal set; }

    /// <summary>Copies this session's invitation, optionally wrapped with the selected profile.</summary>
    public AsyncRelayCommand? CopyInviteCommand { get; internal set; }

    /// <summary>Short confirmation after the latest copy on this session.</summary>
    public string? CopyFeedback => _copyFeedback;

    /// <summary>Whether a copy confirmation is present.</summary>
    public bool HasCopied => !string.IsNullOrEmpty(_copyFeedback);

    internal void SetCopyFeedback(string? feedback)
    {
        if (string.Equals(_copyFeedback, feedback, StringComparison.Ordinal))
            return;
        _copyFeedback = feedback;
        OnPropertyChanged(nameof(CopyFeedback));
        OnPropertyChanged(nameof(HasCopied));
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Play-first presentation logic for the netplay surface. Active sessions take priority;
/// otherwise Join by invite and Host a game are separate front doors. Hosting and stopping always
/// go through the host's reviewed forms; joining and sharing profiles use only scoped delegates.</summary>
public sealed class NetplayViewModel : INotifyPropertyChanged, IDesktopNavigationStatus, IDisposable
{
    internal const string SurfaceId = "netplay.status";
    private const string HostPrefix = "netplay.host.";
    private const string StopPrefix = "netplay.stop.";
    private const string SessionsAction = "sessions";
    private const string PreviewInviteAction = "previewInvite";
    private const string JoinAction = "join";
    private const string InviteAction = "invite";
    private const string GamesAction = "games";

    private readonly DesktopSurfaceContext _context;
    private readonly Func<string, Task> _copyText;
    private readonly Func<SurfaceExchangeRequest, CancellationToken, Task<SurfaceExchangeResult>>? _exchange;
    private readonly Func<Task>? _refreshAsync;
    private readonly IDesktopProfileExchange? _profiles;
    private readonly Dictionary<string, SurfaceItem> _stopItems;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _previewCts;
    private bool _disposed;
    private int _busyDepth;

    private string _joinCodeInput = string.Empty;
    private string? _partyCode;
    private PartyEnvelope? _envelope;
    private PartyInvitePreview? _preview;
    private string? _previewRevision;
    private string _joinPreviewError = string.Empty;
    private string _previewGameName = string.Empty;
    private string _previewHost = string.Empty;
    private string _previewPorts = string.Empty;
    private string _previewExpires = string.Empty;
    private string _previewStatus = string.Empty;
    private bool _previewHasProfile;
    private string _previewProfileText = string.Empty;
    private string _previewProfileNotice = string.Empty;
    private bool _previewProfileUnavailable;
    private bool _previewProfileMismatch;
    private string? _notice;
    private string? _error;
    private IReadOnlyList<PartySessionRow> _sessions = [];
    private IReadOnlyList<PartyGameRow> _hostGames = [];
    private PartyGameRow? _selectedHostGame;

    /// <summary>Creates the view model for one live surface snapshot.</summary>
    public NetplayViewModel(DesktopSurfaceContext context, Func<string, Task> copyText)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(copyText);
        _context = context;
        _copyText = copyText;
        _exchange = context.ExchangeAsync;
        _refreshAsync = context.RefreshAsync;
        _profiles = context.Profiles;
        var items = context.Surface.Sections.SelectMany(section => section.Items).ToArray();
        _stopItems = new Dictionary<string, SurfaceItem>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item.Form is not null && item.Id.StartsWith(StopPrefix, StringComparison.Ordinal))
                _stopItems[item.Id] = item;
        }
        _hostGames = BuildHostGames(items);
        _selectedHostGame = _hostGames.FirstOrDefault();
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
        PreviewJoinCommand = new AsyncRelayCommand(
            () => PreviewJoinAsync(),
            () => !IsBusy && !string.IsNullOrWhiteSpace(_joinCodeInput));
        JoinCommand = new AsyncRelayCommand(() => JoinAsync(), () => CanJoin);
        HostCommand = new RelayCommand(() => RequestHost(_selectedHostGame), () => CanHostNow);
        ChangeInvitationCommand = new RelayCommand(
            ChangeInvitation,
            () => !IsBusy && (_preview is not null || !string.IsNullOrWhiteSpace(_joinCodeInput)));
        ClearNoticeCommand = new RelayCommand(() => { SetNotice(null); SetError(null); });
    }

    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Refreshes the whole surface snapshot through the host and keeps activity
    /// tracked until the route refresh settles.</summary>
    public AsyncRelayCommand RefreshCommand { get; }

    /// <summary>Previews the pasted raw invite or profile envelope.</summary>
    public AsyncRelayCommand PreviewJoinCommand { get; }

    /// <summary>Joins after previewing; imports an attached profile only after explicit consent.</summary>
    public AsyncRelayCommand JoinCommand { get; }

    /// <summary>Opens the existing host form review for the selected game.</summary>
    public RelayCommand HostCommand { get; }

    /// <summary>Clears the current invitation and returns to the paste entry without connecting.</summary>
    public RelayCommand ChangeInvitationCommand { get; }

    /// <summary>Dismisses the current notice or error.</summary>
    public RelayCommand ClearNoticeCommand { get; }

    /// <summary>Pasted invitation; accepts raw RLPARTY1 or the RLPARTYE1 profile envelope.</summary>
    public string JoinCodeInput
    {
        get => _joinCodeInput;
        set
        {
            var next = value ?? string.Empty;
            if (string.Equals(_joinCodeInput, next, StringComparison.Ordinal))
                return;
            _joinCodeInput = next;
            OnPropertyChanged(nameof(JoinCodeInput));
            ResetPreview();
            RaiseJoinCommands();
        }
    }

    /// <summary>Whether a previewed invitation is available.</summary>
    public bool HasJoinPreview => _preview is not null;

    /// <summary>Whether previewing or joining failed.</summary>
    public bool HasJoinPreviewError => _joinPreviewError.Length > 0;

    /// <summary>User-safe preview error.</summary>
    public string JoinPreviewError => _joinPreviewError;

    /// <summary>Whether the Join action is currently possible.</summary>
    public bool CanJoin => _preview is not null && !_previewProfileMismatch && !IsBusy;

    /// <summary>Join button label; avoids implying a profile import when Sharing is unavailable.</summary>
    public string JoinActionLabel => _preview is not null && _previewProfileUnavailable
        ? "Join without profile"
        : "Join";

    /// <summary>Previewed game name (the game id is the only provider-supplied label).</summary>
    public string PreviewGameName => _previewGameName;

    /// <summary>Previewed host name or a neutral Host label.</summary>
    public string PreviewHost => _previewHost;

    /// <summary>Previewed port summary.</summary>
    public string PreviewPorts => _previewPorts;

    /// <summary>Previewed expiry line.</summary>
    public string PreviewExpires => _previewExpires;

    /// <summary>Short preview readiness line.</summary>
    public string PreviewStatus => _previewStatus;

    /// <summary>Whether the invitation carries an optional profile.</summary>
    public bool PreviewHasProfile => _previewHasProfile;

    /// <summary>Explanation of the attached profile's handling.</summary>
    public string PreviewProfileText => _previewProfileText;

    /// <summary>Warning or review hint about the attached profile.</summary>
    public string PreviewProfileNotice => _previewProfileNotice;

    /// <summary>True when the attached profile's game hint does not match the invite game.</summary>
    public bool PreviewProfileMismatch => _previewProfileMismatch;

    /// <summary>Result notice; empty when none.</summary>
    public string Notice => _notice ?? string.Empty;

    /// <summary>Whether a notice is present.</summary>
    public bool HasNotice => !string.IsNullOrEmpty(_notice);

    /// <summary>Result error; empty when none.</summary>
    public string Error => _error ?? string.Empty;

    /// <summary>Whether an error is present.</summary>
    public bool HasError => !string.IsNullOrEmpty(_error);

    /// <summary>Whether a preview, join, copy, or session refresh is in flight.</summary>
    public bool IsBusy => _busyDepth > 0;

    /// <summary>Sidebar badge with the live session count, or null when none are live.</summary>
    public object? Badge
    {
        get
        {
            var live = 0;
            foreach (var session in _sessions)
            {
                if (session.IsLive)
                    live++;
            }
            return live > 0 ? live.ToString(CultureInfo.InvariantCulture) : null;
        }
    }

    /// <summary>Active and remembered sessions; active sessions take priority visually.</summary>
    public IReadOnlyList<PartySessionRow> Sessions => _sessions;

    /// <summary>Whether at least one verified running session exists.</summary>
    public bool HasActiveSessions => _sessions.Any(session => session.IsLive);

    /// <summary>Default full front doors when nothing is running; stale records do not hide them.</summary>
    public bool ShowFrontDoors => !HasActiveSessions;

    /// <summary>Hostable games from the snapshot's host items.</summary>
    public IReadOnlyList<PartyGameRow> HostGames => _hostGames;

    /// <summary>Whether any game can be hosted.</summary>
    public bool HasHostGames => _hostGames.Count > 0;

    /// <summary>Explanatory line when no hostable game is present.</summary>
    public string HostEmptyText => "No games with a netplay adapter are available.";

    /// <summary>Selected host game; defaults to the first available row.</summary>
    public PartyGameRow? SelectedHostGame
    {
        get => _selectedHostGame;
        set
        {
            if (ReferenceEquals(_selectedHostGame, value))
                return;
            _selectedHostGame = value;
            OnPropertyChanged(nameof(SelectedHostGame));
            HostCommand.RaiseCanExecuteChanged();
        }
    }

    private bool CanHostNow => !IsBusy && _selectedHostGame is not null && _context.RequestForm is not null;

    /// <summary>Loads active session details from the backend exchange (snapshot fallback).</summary>
    public async Task InitializeAsync()
    {
        if (_disposed)
            return;
        BeginBusy();
        try
        {
            await LoadGameNamesAsync(_lifetimeCts.Token).ConfigureAwait(true);
            await ReloadSessionsAsync(_lifetimeCts.Token).ConfigureAwait(true);
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>Refreshes the routed surface snapshot and keeps busy while the host refresh runs.
    /// Falls back to the synchronous refresh request when the host exposes no awaitable refresh.</summary>
    private async Task RefreshAsync()
    {
        if (_disposed || IsBusy)
            return;
        if (_refreshAsync is null)
        {
            _context.Refresh();
            return;
        }
        BeginBusy();
        SetError(null);
        SetNotice(null);
        try
        {
            await _refreshAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (!_disposed && exception is not OutOfMemoryException)
        {
            SetError(SafeMessage(exception, "Netplay could not be refreshed."));
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>Cancels in-flight work; called when the host removes the view.</summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _lifetimeCts.Cancel();
        _lifetimeCts.Dispose();
    }

    private IReadOnlyList<PartyGameRow> BuildHostGames(IReadOnlyList<SurfaceItem> items)
    {
        var rows = new List<PartyGameRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.Form is null
                || !item.Id.StartsWith(HostPrefix, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(item.GameId)
                || !seen.Add(item.GameId))
            {
                continue;
            }
            rows.Add(new PartyGameRow(
                item.GameId,
                DisplayNameFromHostItem(item, item.GameId),
                SafeText(item.Subtitle, string.Empty, 256),
                item.Id));
        }
        return rows;
    }

    private static string DisplayNameFromHostItem(SurfaceItem item, string gameId)
    {
        var title = item.Title?.Trim() ?? string.Empty;
        if (title.StartsWith("Host ", StringComparison.OrdinalIgnoreCase))
        {
            var rest = title[5..].Trim();
            if (rest.Length > 0 && !rest.Equals("this game", StringComparison.OrdinalIgnoreCase))
                return SafeText(rest, gameId, 128);
        }
        return gameId;
    }

    private async Task LoadGameNamesAsync(CancellationToken ct)
    {
        if (_exchange is null || _disposed)
            return;
        IReadOnlyList<PartyGameInfo> infos;
        try
        {
            var result = await _exchange(
                new SurfaceExchangeRequest(SurfaceId, GamesAction),
                ct).ConfigureAwait(true);
            infos = PartyExchangeJson.ParseGames(result.Output);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return;
        }
        if (_disposed || infos.Count == 0 || _hostGames.Count == 0)
            return;
        var selected = _selectedHostGame?.GameId;
        var updated = _hostGames.Select(row =>
        {
            foreach (var info in infos)
            {
                var sameItem = info.HostItemId is { Length: > 0 } itemId
                    && string.Equals(itemId, row.HostItemId, StringComparison.Ordinal);
                if (!sameItem && !PartyGameIds.Equal(info.GameId, row.GameId))
                    continue;
                var name = SafeText(info.DisplayName, string.Empty, 128);
                return name.Length == 0
                    ? row
                    : new PartyGameRow(row.GameId, name, row.Description, row.HostItemId);
            }
            return row;
        }).ToArray();
        _hostGames = updated;
        _selectedHostGame = updated.FirstOrDefault(row =>
            string.Equals(row.GameId, selected, StringComparison.OrdinalIgnoreCase)) ?? updated.FirstOrDefault();
        OnPropertyChanged(nameof(HostGames));
        OnPropertyChanged(nameof(SelectedHostGame));
        OnPropertyChanged(nameof(HasHostGames));
        HostCommand.RaiseCanExecuteChanged();
    }

    private async Task ReloadSessionsAsync(CancellationToken ct)
    {
        IReadOnlyList<PartySessionInfo>? infos = null;
        if (_exchange is not null)
        {
            try
            {
                var result = await _exchange(
                    new SurfaceExchangeRequest(SurfaceId, SessionsAction),
                    ct).ConfigureAwait(true);
                infos = PartyExchangeJson.ParseSessions(result.Output);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                SetError(SafeMessage(exception, "Active sessions could not be refreshed."));
            }
        }
        if (_disposed)
            return;
        IReadOnlyList<PartySessionRow> rows;
        if (infos is not null)
        {
            rows = infos.Select(BuildExchangeRow).ToArray();
        }
        else
        {
            rows = BuildFallbackRows();
        }
        _sessions = rows;
        OnPropertyChanged(nameof(Sessions));
        OnPropertyChanged(nameof(HasActiveSessions));
        OnPropertyChanged(nameof(ShowFrontDoors));
        OnPropertyChanged(nameof(Badge));
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private PartySessionRow AttachRowCommands(PartySessionRow row)
    {
        row.StopCommand = new RelayCommand(() => RequestStop(row));
        row.CopyInviteCommand = new AsyncRelayCommand(() => CopyInviteAsync(row));
        return row;
    }

    private PartySessionRow BuildExchangeRow(PartySessionInfo info)
    {
        var isHost = string.Equals(info.Role, "host", StringComparison.Ordinal);
        var isLive = info.Live && string.Equals(info.State, "running", StringComparison.Ordinal);
        var role = isHost ? "Host" : string.Equals(info.Role, "join", StringComparison.Ordinal) ? "Join" : "Netplay";
        SurfaceItem? stopItem = null;
        if (info.StopItemId is { Length: > 0 } stopId)
            _stopItems.TryGetValue(stopId, out stopItem);
        var stopItemId = stopItem?.Id;
        var stopLabel = stopItem?.Form?.Submit is { Length: > 0 } submit
            ? submit
            : isLive ? "Stop session" : "Clear session record";
        var profiles = BuildProfiles(info.GameId);
        var row = new PartySessionRow(
            info.SessionId,
            SafeText(info.GameId, string.Empty, 128),
            GameTitle(info.GameId),
            role,
            StateLabel(info.State),
            isLive,
            BuildStatusText(info, isHost, isLive),
            stopLabel,
            stopItemId,
            canStop: stopItemId is not null && _context.RequestForm is not null,
            canCopyInvite: isHost && isLive && _exchange is not null && info.GameId.Length > 0,
            hasPlayers: info.Players is not null,
            playersText: FormatPlayers(info.Players),
            hasLatency: info.LatencyMs is not null,
            latencyText: info.LatencyMs is int latency ? $"{latency.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty,
            profiles);
        return AttachRowCommands(row);
    }

    private IReadOnlyList<PartySessionRow> BuildFallbackRows()
    {
        var rows = new List<PartySessionRow>(_stopItems.Count);
        foreach (var item in _stopItems.Values)
        {
            var title = SafeText(item.Title, "Netplay session", 128);
            var isHost = title.StartsWith("Host", StringComparison.OrdinalIgnoreCase);
            var role = isHost
                ? "Host"
                : title.StartsWith("Join", StringComparison.OrdinalIgnoreCase) ? "Join" : "Netplay";
            var subtitle = SafeText(item.Subtitle, "Status unknown", 256);
            var state = ParseState(subtitle);
            var stateLabel = StateLabel(state);
            var isLive = string.Equals(state, "running", StringComparison.Ordinal);
            var gameId = SafeText(item.GameId, string.Empty, 128);
            var profiles = BuildProfiles(gameId);
            var row = new PartySessionRow(
                item.Id,
                gameId,
                string.IsNullOrWhiteSpace(gameId) ? "Netplay" : gameId,
                role,
                stateLabel,
                isLive,
                FallbackDetails(subtitle, stateLabel),
                item.Form?.Submit is { Length: > 0 } submit ? submit : isLive ? "Stop session" : "Clear session record",
                item.Id,
                canStop: _context.RequestForm is not null,
                canCopyInvite: false,
                hasPlayers: false,
                playersText: string.Empty,
                hasLatency: false,
                latencyText: string.Empty,
                profiles);
            rows.Add(AttachRowCommands(row));
        }
        return rows;
    }

    private IReadOnlyList<PartyProfileRow> BuildProfiles(string gameId)
    {
        var profiles = new List<PartyProfileRow> { PartyProfileRow.None };
        if (_profiles is null || string.IsNullOrWhiteSpace(gameId))
            return profiles;
        IReadOnlyList<DesktopProfileOption>? options;
        try
        {
            options = _profiles.Profiles(gameId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return profiles;
        }
        if (options is null)
            return profiles;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (option is null
                || string.IsNullOrWhiteSpace(option.Id)
                || option.Id.Length > 128
                || ContainsControl(option.Id)
                || !seen.Add(option.Id))
            {
                continue;
            }
            profiles.Add(new PartyProfileRow(option.Id, SafeText(option.Name, option.Id, 128)));
        }
        return profiles;
    }

    private string GameTitle(string gameId)
    {
        if (!string.IsNullOrWhiteSpace(gameId))
        {
            foreach (var game in _hostGames)
            {
                if (PartyGameIds.Equal(game.GameId, gameId))
                    return game.Title;
            }
        }
        return SafeText(gameId, "Netplay", 128);
    }

    private static string StateLabel(string? state) => state switch
    {
        "running" => "Running",
        "failed" => "Failed",
        "not-running" => "Not running",
        "unknown" => "Status unknown",
        _ => SafeText(state, "Status unknown", 32),
    };

    private static string BuildStatusText(PartySessionInfo info, bool isHost, bool isLive)
    {
        if (!isLive)
            return string.Empty;
        if (isHost)
        {
            var parts = new List<string>(2);
            if (info.Port is int port)
                parts.Add($"port {port.ToString(CultureInfo.InvariantCulture)}");
            if (info.UdpPort is int udp)
                parts.Add($"udp {udp.ToString(CultureInfo.InvariantCulture)}");
            return string.Join(", ", parts);
        }
        var address = SafeAddress(info.Address, info.Port);
        return address is null ? string.Empty : $"Connect to {address}";
    }

    private static string FallbackDetails(string subtitle, string stateLabel)
    {
        var parts = subtitle
            .Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var details = new List<string>(parts.Length);
        for (var index = 0; index < parts.Length; index++)
        {
            var part = parts[index].Trim();
            if (part.Length == 0 || index == 0)
                continue;
            if (string.Equals(part, stateLabel, StringComparison.OrdinalIgnoreCase)
                || part is "running" or "not running" or "not-running" or "failed"
                    or "status unknown" or "unknown")
            {
                continue;
            }
            details.Add(part);
        }
        return string.Join(" · ", details);
    }

    private static string? SafeAddress(string? address, int? port)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;
        var text = address.Trim();
        if (text.Length > 64 || ContainsControl(text) || text.StartsWith("RLPARTY", StringComparison.Ordinal))
            return null;
        if (text.Contains(':', StringComparison.Ordinal))
            return text;
        return port is int value ? $"{text}:{value.ToString(CultureInfo.InvariantCulture)}" : text;
    }

    private static string ParseState(string subtitle)
    {
        foreach (var part in subtitle.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "running": return "running";
                case "failed": return "failed";
                case "not running": return "not-running";
                case "status unknown": return "unknown";
            }
        }
        return "unknown";
    }

    private void RequestHost(PartyGameRow? game)
    {
        if (game is null || _context.RequestForm is null || IsBusy)
            return;
        if (!_hostGames.Any(row => string.Equals(row.HostItemId, game.HostItemId, StringComparison.Ordinal)))
        {
            SetError("This game is no longer available to host. Refresh and try again.");
            return;
        }
        SetError(null);
        SetNotice(null);
        _context.RequestForm(game.HostItemId);
    }

    private void RequestStop(PartySessionRow? row)
    {
        if (row is null || !row.CanStop || IsBusy)
            return;
        if (row.StopItemId is not { Length: > 0 } stopId
            || !_stopItems.ContainsKey(stopId)
            || _context.RequestForm is null)
        {
            SetError("This session can no longer be stopped here. Refresh and try again.");
            return;
        }
        SetError(null);
        SetNotice(null);
        _context.RequestForm(stopId);
    }

    private void ChangeInvitation()
    {
        if (_disposed || IsBusy)
            return;
        SetError(null);
        SetNotice(null);
        if (_joinCodeInput.Length > 0)
        {
            _joinCodeInput = string.Empty;
            OnPropertyChanged(nameof(JoinCodeInput));
        }
        ResetPreview();
        RaiseJoinCommands();
    }

    private async Task PreviewJoinAsync()
    {
        if (_disposed || IsBusy)
            return;
        ResetPreview();
        _previewCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var ct = _previewCts.Token;
        BeginBusy();
        SetError(null);
        SetNotice(null);
        try
        {
            if (!PartyProfileEnvelope.TrySplit(JoinCodeInput, out var party, out var envelope, out var splitError))
            {
                SetJoinPreviewError(splitError);
                return;
            }
            if (_exchange is null)
            {
                SetJoinPreviewError("Party invitations need the Netplay backend. Refresh or restart the module.");
                return;
            }
            SurfaceExchangeResult result;
            try
            {
                result = await _exchange(
                    new SurfaceExchangeRequest(SurfaceId, PreviewInviteAction, Input: party),
                    ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                SetJoinPreviewError(SafeMessage(exception, "The invitation could not be previewed."));
                return;
            }
            if (ct.IsCancellationRequested || _disposed)
                return;
            if (!PartyExchangeJson.TryParsePreview(result.Output, out var preview, out var parseError))
            {
                SetJoinPreviewError(parseError);
                return;
            }
            ApplyPreview(party, envelope, preview, result.Revision);
        }
        finally
        {
            EndBusy();
        }
    }

    private void ApplyPreview(
        string party,
        PartyEnvelope? envelope,
        PartyInvitePreview preview,
        string? revision)
    {
        _partyCode = party;
        _envelope = envelope;
        _preview = preview;
        _previewRevision = revision;
        _joinPreviewError = string.Empty;
        var gameId = SafeText(preview.GameId, string.Empty, 128);
        _previewGameName = SafeText(preview.GameName, gameId.Length > 0 ? gameId : "Netplay", 128);
        _previewHost = SafeText(preview.HostName, "Host", 128);
        _previewPorts = FormatPorts(preview.Protocol, preview.Port, preview.UdpPort);
        _previewExpires = FormatExpires(preview.ExpiresAt);
        _previewStatus = "Ready to join";
        _previewHasProfile = envelope is not null;
        var mismatch = envelope?.ProfileGameId is { Length: > 0 } hint
            && !PartyGameIds.Equal(hint, preview.GameId);
        _previewProfileMismatch = mismatch;
        _previewProfileUnavailable = envelope is not null && _profiles is null;
        if (envelope is null)
        {
            _previewProfileText = string.Empty;
            _previewProfileNotice = string.Empty;
        }
        else if (mismatch)
        {
            _previewProfileText = "This invitation carries a profile for a different game.";
            _previewProfileNotice =
                $"The invitation is for {SafeText(preview.GameId, "another game", 128)}, "
                + $"but the attached profile is for {SafeText(envelope.ProfileGameId, "another game", 128)}.";
        }
        else if (_profiles is null)
        {
            _previewProfileText = "Profile sharing is unavailable here, so the attached profile cannot be imported.";
            _previewProfileNotice = "You can still join the party without the profile.";
        }
        else
        {
            _previewProfileText = "This invitation includes a shared profile. You will review it before joining.";
            _previewProfileNotice = "Sharing shows the profile preview and asks for confirmation before anything is imported.";
        }
        RaisePreviewProperties();
    }

    private async Task JoinAsync()
    {
        if (_disposed || IsBusy)
            return;
        var party = _partyCode;
        var preview = _preview;
        var envelope = _envelope;
        var revision = _previewRevision;
        if (party is null || preview is null || _previewProfileMismatch)
            return;
        var ct = _lifetimeCts.Token;
        BeginBusy();
        SetError(null);
        SetNotice(null);
        try
        {
            if (envelope is not null && _profiles is not null)
            {
                bool accepted;
                try
                {
                    accepted = await _profiles.ReceiveAsync(envelope.ProfileCode, preview.GameId, ct)
                        .ConfigureAwait(true);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    SetNotice("Profile import was cancelled. Nothing was joined.");
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    SetError(SafeMessage(exception, "The shared profile could not be reviewed or imported."));
                    return;
                }
                if (!accepted)
                {
                    SetNotice("Profile import was cancelled. Nothing was joined.");
                    return;
                }
            }
            if (_exchange is null)
            {
                SetError("Party invitations need the Netplay backend.");
                return;
            }
            try
            {
                await _exchange(
                    new SurfaceExchangeRequest(
                        SurfaceId,
                        JoinAction,
                        Input: party,
                        Options: new Dictionary<string, string> { ["launch"] = "false" },
                        Revision: revision),
                    ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                SetError(SafeMessage(exception, "Could not join the party."));
                return;
            }
            if (_disposed)
                return;
            SetNotice(envelope is not null && _profiles is null
                ? "Joined the party without the shared profile."
                : "Joined the party.");
            ClearJoinState();
            _context.Refresh();
        }
        finally
        {
            EndBusy();
        }
    }

    private async Task CopyInviteAsync(PartySessionRow? row)
    {
        if (_disposed || row is null || !row.CanCopyInvite || IsBusy)
            return;
        if (_exchange is null)
        {
            SetError("Invitation codes are unavailable on this surface.");
            return;
        }
        var ct = _lifetimeCts.Token;
        row.SetCopyFeedback(null);
        BeginBusy();
        SetError(null);
        SetNotice(null);
        try
        {
            SurfaceExchangeResult result;
            try
            {
                result = await _exchange(
                    new SurfaceExchangeRequest(SurfaceId, InviteAction, Input: row.SessionId),
                    ct).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                SetError(SafeMessage(exception, "The invitation could not be read."));
                return;
            }
            var raw = result.Output?.Trim() ?? string.Empty;
            if (!IsRawPartyCode(raw))
            {
                SetError("The invitation code is unavailable or no longer valid.");
                return;
            }
            var profile = row.SelectedProfile;
            var output = raw;
            if (!profile.IsNone)
            {
                if (_profiles is null)
                {
                    SetError("Profile sharing is unavailable. Select No profile to copy the invitation alone.");
                    return;
                }
                string exported;
                try
                {
                    exported = (await _profiles.ExportAsync(profile.Id, ct).ConfigureAwait(true)) ?? string.Empty;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    SetError(SafeMessage(exception, "The selected profile could not be exported."));
                    return;
                }
                if (string.IsNullOrWhiteSpace(exported))
                {
                    SetError("The selected profile could not be exported. Nothing was copied.");
                    return;
                }
                try
                {
                    output = PartyProfileEnvelope.Pack(raw, exported, row.GameId);
                }
                catch (ArgumentException exception)
                {
                    SetError(SafeMessage(exception, "The selected profile could not be attached."));
                    return;
                }
            }
            try
            {
                await _copyText(output).ConfigureAwait(true);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                SetError(SafeMessage(exception, "The invitation could not be copied to the clipboard."));
                return;
            }
            var feedback = profile.IsNone
                ? "Invitation copied."
                : "Invitation with profile copied.";
            row.SetCopyFeedback(feedback);
            SetNotice(feedback);
        }
        finally
        {
            EndBusy();
        }
    }

    private static bool IsRawPartyCode(string code) =>
        code.Length > PartyProfileEnvelope.PartyPrefix.Length
        && code.Length <= PartyProfileEnvelope.MaxPartyChars
        && code.StartsWith(PartyProfileEnvelope.PartyPrefix, StringComparison.Ordinal)
        && !code.Any(character => char.IsControl(character) || char.IsWhiteSpace(character));

    private void ClearJoinState()
    {
        CancelPreviewRequest();
        _joinCodeInput = string.Empty;
        OnPropertyChanged(nameof(JoinCodeInput));
        ResetPreview();
        RaiseJoinCommands();
    }

    private void CancelPreviewRequest()
    {
        if (_previewCts is null)
            return;
        try
        {
            _previewCts.Cancel();
        }
        finally
        {
            _previewCts.Dispose();
            _previewCts = null;
        }
    }

    private void ResetPreview()
    {
        CancelPreviewRequest();
        _partyCode = null;
        _envelope = null;
        _preview = null;
        _previewRevision = null;
        _joinPreviewError = string.Empty;
        _previewGameName = string.Empty;
        _previewHost = string.Empty;
        _previewPorts = string.Empty;
        _previewExpires = string.Empty;
        _previewStatus = string.Empty;
        _previewHasProfile = false;
        _previewProfileText = string.Empty;
        _previewProfileNotice = string.Empty;
        _previewProfileUnavailable = false;
        _previewProfileMismatch = false;
        RaisePreviewProperties();
    }

    private void SetJoinPreviewError(string message)
    {
        ResetPreview();
        _joinPreviewError = message;
        OnPropertyChanged(nameof(JoinPreviewError));
        OnPropertyChanged(nameof(HasJoinPreviewError));
        RaiseJoinCommands();
    }

    private void RaisePreviewProperties()
    {
        OnPropertyChanged(nameof(HasJoinPreview));
        OnPropertyChanged(nameof(HasJoinPreviewError));
        OnPropertyChanged(nameof(JoinPreviewError));
        OnPropertyChanged(nameof(PreviewGameName));
        OnPropertyChanged(nameof(PreviewHost));
        OnPropertyChanged(nameof(PreviewPorts));
        OnPropertyChanged(nameof(PreviewExpires));
        OnPropertyChanged(nameof(PreviewStatus));
        OnPropertyChanged(nameof(PreviewHasProfile));
        OnPropertyChanged(nameof(PreviewProfileText));
        OnPropertyChanged(nameof(PreviewProfileNotice));
        OnPropertyChanged(nameof(PreviewProfileMismatch));
        OnPropertyChanged(nameof(JoinActionLabel));
        RaiseJoinCommands();
    }

    private void RaiseJoinCommands()
    {
        OnPropertyChanged(nameof(CanJoin));
        OnPropertyChanged(nameof(JoinActionLabel));
        PreviewJoinCommand.RaiseCanExecuteChanged();
        JoinCommand.RaiseCanExecuteChanged();
        ChangeInvitationCommand.RaiseCanExecuteChanged();
    }

    private void SetNotice(string? message)
    {
        if (string.Equals(_notice, message, StringComparison.Ordinal))
            return;
        _notice = string.IsNullOrEmpty(message) ? null : message;
        OnPropertyChanged(nameof(Notice));
        OnPropertyChanged(nameof(HasNotice));
    }

    private void SetError(string? message)
    {
        if (string.Equals(_error, message, StringComparison.Ordinal))
            return;
        _error = string.IsNullOrEmpty(message) ? null : message;
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }

    private void BeginBusy()
    {
        _busyDepth++;
        if (_busyDepth != 1)
            return;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanJoin));
        RefreshCommand.RaiseCanExecuteChanged();
        PreviewJoinCommand.RaiseCanExecuteChanged();
        JoinCommand.RaiseCanExecuteChanged();
        HostCommand.RaiseCanExecuteChanged();
        ChangeInvitationCommand.RaiseCanExecuteChanged();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EndBusy()
    {
        if (_busyDepth == 0)
            return;
        _busyDepth--;
        if (_busyDepth != 0 || _disposed)
            return;
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanJoin));
        RefreshCommand.RaiseCanExecuteChanged();
        PreviewJoinCommand.RaiseCanExecuteChanged();
        JoinCommand.RaiseCanExecuteChanged();
        HostCommand.RaiseCanExecuteChanged();
        ChangeInvitationCommand.RaiseCanExecuteChanged();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static string FormatPorts(string? protocol, int? port, int? udpPort)
    {
        var value = (protocol ?? "tcp").Trim().ToLowerInvariant();
        var hasTcp = value is "tcp" or "tcp+udp";
        var hasUdp = value is "udp" or "tcp+udp";
        var parts = new List<string>(2);
        if (hasTcp)
        {
            parts.Add(port is int tcp
                ? $"TCP {tcp.ToString(CultureInfo.InvariantCulture)}"
                : "TCP");
        }
        if (hasUdp)
        {
            if (udpPort is int udp)
                parts.Add($"UDP {udp.ToString(CultureInfo.InvariantCulture)}");
            else if (string.Equals(value, "udp", StringComparison.Ordinal) && port is int only)
                parts.Add($"UDP {only.ToString(CultureInfo.InvariantCulture)}");
            else
                parts.Add("UDP");
        }
        if (parts.Count > 0)
            return string.Join(" · ", parts);
        var label = SafeText(protocol, "TCP", 16).ToUpperInvariant();
        return port is int single
            ? $"{label} {single.ToString(CultureInfo.InvariantCulture)}"
            : label;
    }

    private static string FormatExpires(string? expiresAt)
    {
        if (string.IsNullOrWhiteSpace(expiresAt))
            return string.Empty;
        if (!DateTimeOffset.TryParse(
                expiresAt,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var expiry))
        {
            return SafeText(expiresAt, string.Empty, 64);
        }
        return $"Expires {expiry.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC";
    }

    private static string FormatPlayers(int? players)
    {
        if (players is not int count)
            return string.Empty;
        return count == 1
            ? "1 player"
            : $"{count.ToString(CultureInfo.InvariantCulture)} players";
    }

    private static string SafeText(string? value, string fallback, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var cleaned = new string(value.Where(character => !char.IsControl(character)).ToArray()).Trim();
        if (cleaned.Length == 0)
            return fallback;
        return cleaned.Length <= maximum ? cleaned : cleaned[..maximum].TrimEnd();
    }

    private static string SafeMessage(Exception exception, string fallback)
    {
        var text = SafeText(exception.Message, fallback, 512);
        return text.Length == 0 ? fallback : text;
    }

    private static bool ContainsControl(string value)
    {
        foreach (var character in value)
        {
            if (char.IsControl(character))
                return true;
        }
        return false;
    }
}
