using FluentAssertions;
using Re.Module.Netplay.Desktop;
using Re.Product;
using Rook.Desktop.Sdk;

namespace Re.Module.Netplay.Tests;

/// <summary>Sidebar navigation status edges for the native netplay surface.</summary>
public sealed class DesktopNavigationStatusTests
{
    private static ModuleSurface Surface() =>
        new(
            "netplay.status",
            "Netplay",
            [
                new SurfaceSection("netplay.overview", "Netplay",
                    [new SurfaceItem("netplay.overview.empty", "No netplay sessions", "Host a game to start.")]),
                new SurfaceSection("netplay.games", "Games", []),
            ]);

    [Fact]
    public async Task Badge_counts_live_sessions_and_refresh_stays_busy_until_host_refresh_completes()
    {
        var sessions = """
            [
              {"sessionId":"s1","gameId":"minecraft","role":"host","state":"running","live":true,
               "players":2,"port":25565,"udpPort":19132},
              {"sessionId":"s2","gameId":"minecraft","role":"join","state":"not-running","live":false}
            ]
            """;
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new DesktopSurfaceContext(
            Surface(),
            _ => { },
            () => { },
            () => { },
            false)
        {
            ExchangeAsync = (request, _) => Task.FromResult(new SurfaceExchangeResult(
                request.Action == "sessions" ? sessions : "[]")),
            RefreshAsync = () => refreshGate.Task,
        };
        var vm = new NetplayViewModel(context, _ => Task.CompletedTask);
        var changes = 0;
        vm.Changed += (_, _) => changes++;

        await vm.InitializeAsync();

        vm.IsBusy.Should().BeFalse();
        vm.Badge.Should().Be("1", "only verified live sessions count toward the badge");

        var refresh = vm.RefreshCommand.ExecuteAsync();
        vm.IsBusy.Should().BeTrue("refresh activity is tracked while the host route refresh runs");
        vm.RefreshCommand.CanExecute(null).Should().BeFalse();
        vm.Badge.Should().Be("1");
        changes.Should().BeGreaterThan(0);

        refreshGate.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(8));

        vm.IsBusy.Should().BeFalse();
        vm.RefreshCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Refresh_disposal_releases_busy_without_notifying_after_the_view_is_removed()
    {
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new DesktopSurfaceContext(
            Surface(),
            _ => { },
            () => { },
            () => { },
            false)
        {
            ExchangeAsync = (request, _) => Task.FromResult(new SurfaceExchangeResult(
                request.Action == "sessions" ? "[]" : "[]")),
            RefreshAsync = () => refreshGate.Task,
        };
        var vm = new NetplayViewModel(context, _ => Task.CompletedTask);
        await vm.InitializeAsync();
        vm.Badge.Should().BeNull("no live sessions means no badge");

        var refresh = vm.RefreshCommand.ExecuteAsync();
        vm.IsBusy.Should().BeTrue();
        vm.Dispose();
        var notificationsAfterDispose = 0;
        vm.Changed += (_, _) => notificationsAfterDispose++;
        vm.PropertyChanged += (_, _) => notificationsAfterDispose++;

        refreshGate.SetResult();
        await refresh.WaitAsync(TimeSpan.FromSeconds(8));

        notificationsAfterDispose.Should().Be(0);
        vm.IsBusy.Should().BeFalse();
    }
}
