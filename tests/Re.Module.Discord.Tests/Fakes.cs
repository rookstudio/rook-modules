using Re.Abi;
using Re.Platform;
using Re.Module.Sdk;
using Re.Product;

namespace Re.Module.Discord.Tests;

internal sealed class FakeEnvironment : IPlatformEnvironment
{
    public Dictionary<string, string?> Values { get; } = new(StringComparer.Ordinal);

    public bool Windows { get; init; }

    public string? GetEnvironmentVariable(string name) =>
        Values.TryGetValue(name, out var value) ? value : null;

    public string GetFolderPath(Environment.SpecialFolder folder) =>
        Path.GetTempPath();

    public string ExpandEnvironmentVariables(string value) => value;

    public string UserName => "tester";

    public bool IsWindows => Windows;

    public bool IsLinux => !Windows;
}

internal sealed class FakePlayStats : IPlayStats
{
    public PlaySession? Current { get; set; }

    public Task<PlaySession?> CurrentAsync(string? gameId = null, CancellationToken ct = default) =>
        Task.FromResult(Current);

    public Task<IReadOnlyList<PlaySession>> RunningAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<PlaySession>>(
            Current is null ? [] : [Current]);

    public Task<PlaySession?> RunningForAsync(
        string gameId, string? instanceId = null, CancellationToken ct = default) =>
        Task.FromResult(Current is not null
            && string.Equals(Current.State, PlaySessionStates.Running, StringComparison.Ordinal)
            && string.Equals(Current.GameId, gameId, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(instanceId)
                || string.Equals(Current.InstanceId, instanceId, StringComparison.Ordinal))
                ? Current
                : null);

    public Task<PlaySession?> GetSessionAsync(
        string sessionId, CancellationToken ct = default) =>
        Task.FromResult(Current?.SessionId == sessionId ? Current : null);

    public Task<PlaySessionList> SessionsAsync(
        PlaySessionQuery query, CancellationToken ct = default) =>
        Task.FromResult(new PlaySessionList(Current is null ? [] : [Current]));

    public Task<GameStats?> GetGameAsync(
        string gameId, CancellationToken ct = default) =>
        Task.FromResult<GameStats?>(null);

    public Task<IReadOnlyList<GameStats>> ListGamesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GameStats>>([]);

    public Task<PlayStatsSummary> SummaryAsync(CancellationToken ct = default) =>
        Task.FromResult(new PlayStatsSummary(
            0, 0, 0, 0, 0, 0, [], Current is null ? [] : [Current]));

    public Task<int> ReconcileAsync(CancellationToken ct = default) => Task.FromResult(0);

    public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
}

internal sealed class FakeDiscordIpc : IDiscordIpc
{
    public int ConnectCount { get; private set; }

    public bool IsConnected { get; private set; }

    public event Action<DiscordJoinRequest>? JoinRequested;

    public string? Endpoint => IsConnected ? "fake-discord-ipc" : null;

    public string? LastError { get; set; }

    public List<DiscordActivity?> Activities { get; } = [];

    public Exception? ConnectFailure { get; set; }

    public Func<DiscordActivity?, Exception?>? ActivityFailure { get; set; }

    public Task ConnectAsync(string clientId, CancellationToken ct)
    {
        ConnectCount++;
        if (ConnectFailure is not null)
            throw ConnectFailure;
        IsConnected = true;
        return Task.CompletedTask;
    }

    public Task SetActivityAsync(DiscordActivity? activity, CancellationToken ct)
    {
        var failure = ActivityFailure?.Invoke(activity);
        if (failure is not null)
            throw failure;
        Activities.Add(activity);
        return Task.CompletedTask;
    }

    public void RaiseJoin(DiscordJoinRequest request) => JoinRequested?.Invoke(request);

    public ValueTask DisposeAsync()
    {
        IsConnected = false;
        return ValueTask.CompletedTask;
    }
}

internal sealed class MemoryTransport(byte[] input) : IDiscordTransport
{
    private readonly MemoryStream _input = new(input);
    private readonly MemoryStream _output = new();

    public bool BlockOnEnd { get; init; }

    public bool IsConnected => true;

    public string? Endpoint => "memory";

    public byte[] Written => _output.ToArray();

    public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
        _output.WriteAsync(data, ct);

    public async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
    {
        if (BlockOnEnd && _input.Position == _input.Length)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return 0;
        }
        return await _input.ReadAsync(buffer, ct);
    }

    public ValueTask DisposeAsync()
    {
        _input.Dispose();
        _output.Dispose();
        return ValueTask.CompletedTask;
    }
}

internal static class TestSessions
{
    internal static PlaySession Running(
        string gameName = "Example",
        string? instanceName = "Test World",
        int? processId = 4242,
        bool nativeRichPresence = false) =>
        new(
            "session-1",
            "eco:example",
            gameName,
            instanceName is null ? null : "instance-1",
            instanceName,
            null,
            null,
            null,
            PlaySessionSources.Kernel,
            PlayTrackingModes.Supervised,
            PlaySessionStates.Running,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            null,
            0,
            processId,
            null,
            DateTimeOffset.UtcNow,
            null,
            null,
            nativeRichPresence);
}

internal static class TestOptions
{
    internal static ModuleOptions Create(params (string Key, string Value)[] values)
    {
        var configuration = values.ToDictionary(
            pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        return new ModuleOptions(false, null, configuration).WithSettings(
        [
            "RL_DISCORD_CLIENT_ID",
            "RELIB_DISCORD_CLIENT_ID",
            "RL_DISCORD_ENABLED",
            "RL_DISCORD_GAME_ACTIVITY",
            "RL_DISCORD_JOIN",
        ]);
    }
}

internal sealed class StreamTransport(Stream stream) : IDiscordTransport
{
    public bool IsConnected => true;

    public string? Endpoint => "stream";

    public Task ConnectAsync(CancellationToken ct) => Task.CompletedTask;

    public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct) =>
        stream.WriteAsync(data, ct);

    public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct) =>
        stream.ReadAsync(buffer, ct);

    public ValueTask DisposeAsync()
    {
        stream.Dispose();
        return ValueTask.CompletedTask;
    }
}
