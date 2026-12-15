using FluentAssertions;

namespace Re.Steam.Tests;

public sealed class SteamWorkshopSettleTests
{
    [Fact]
    public async Task SettlesOnTwoAgreeingSamples()
    {
        var samples = new Queue<(int, long)?>(
        [
            null,
            (2, 100),
            (2, 100),
        ]);
        var polls = 0;

        var settled = await SteamWorkshopSettle.WaitForStableAsync<(int, long)>(
            () =>
            {
                polls++;
                return samples.Count > 0 ? samples.Dequeue() : (2, 100);
            },
            TimeSpan.FromSeconds(30),
            "timed out",
            delay: (_, _) => Task.CompletedTask);

        settled.Should().Be((2, 100));
        polls.Should().Be(3);
    }

    [Fact]
    public async Task GrowingSamplesNeverSettle()
    {
        var size = 0L;
        var polls = 0;

        // The deadline must be generous enough that a loaded runner still polls twice before it
        // expires; the assertion is about the growing sample never settling, not about 5 ms.
        var act = () => SteamWorkshopSettle.WaitForStableAsync<(int, long)>(
            () =>
            {
                polls++;
                size += 10;
                return (1, size);
            },
            TimeSpan.FromMilliseconds(500),
            "item never stopped growing",
            delay: (_, _) => Task.Delay(TimeSpan.FromMilliseconds(5)));

        await act.Should().ThrowAsync<TimeoutException>()
            .WithMessage("item never stopped growing");
        polls.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task ReportsEveryWaitButNotTheFirstSample()
    {
        var samples = 0;
        var waiting = 0;

        await SteamWorkshopSettle.WaitForStableAsync<(int, long)>(
            () =>
            {
                samples++;
                return (1, 1);
            },
            TimeSpan.FromSeconds(30),
            "timed out",
            onWaiting: () => waiting++,
            delay: (_, _) => Task.CompletedTask);

        waiting.Should().Be(1);
        samples.Should().Be(2);
    }

    [Fact]
    public async Task CancellationStopsThePoll()
    {
        using var cancellation = new CancellationTokenSource();

        var act = () => SteamWorkshopSettle.WaitForStableAsync<(int, long)>(
            () => null,
            TimeSpan.FromSeconds(30),
            "timed out",
            delay: (_, token) =>
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            ct: cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
