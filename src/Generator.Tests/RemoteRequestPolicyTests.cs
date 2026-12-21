using System.Net;

namespace Generator.Tests;

[TestClass]
public sealed class RemoteRequestPolicyTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Gap starts after successful request finishes")]
    [DataRow(true, DisplayName = "Gap starts after failed request finishes")]
    public async Task SendAsync_WaitsFiveSecondsAfterCompletion(bool failFirst)
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch, autoAdvance: false);
        using var requests = new RemoteRequestPolicy(clock);
        var first = requests.SendAsync(_ =>
        {
            Assert.IsEmpty(clock.Delays);
            clock.Advance(TimeSpan.FromSeconds(10));
            return failFirst ? Task.FromException<int>(new HttpRequestException("blocked")) : Task.FromResult(1);
        }, CancellationToken.None);

        if (failFirst)
            await Assert.ThrowsExactlyAsync<HttpRequestException>(() => first);
        else
            Assert.AreEqual(1, await first);

        var next = requests.SendAsync(_ => Task.FromResult(clock.GetTimestamp()), CancellationToken.None);
        await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(5) }, clock.Delays);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.IsFalse(next.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.AreEqual(TimeSpan.FromSeconds(15).Ticks, await next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(0, 5, DisplayName = "No elapsed gap waits five seconds")]
    [DataRow(3, 2, DisplayName = "Partial elapsed gap waits only the remainder")]
    [DataRow(5, 0, DisplayName = "Exact elapsed gap needs no extra wait")]
    [DataRow(8, 0, DisplayName = "Long elapsed gap needs no extra wait")]
    public async Task SendAsync_WaitsOnlyRemainingGap(int elapsedSeconds, int remainingSeconds)
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        using var requests = new RemoteRequestPolicy(clock);
        await requests.SendAsync(_ => Task.FromResult(true), CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));

        await requests.SendAsync(_ => Task.FromResult(true), CancellationToken.None);

        CollectionAssert.AreEqual(remainingSeconds > 0
            ? new[] { TimeSpan.FromSeconds(remainingSeconds) }
            : Array.Empty<TimeSpan>(), clock.Delays);
    }

    [TestMethod]
    public async Task SendAsync_CancelledGap_StopsBeforeNextRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch, autoAdvance: false);
        using var requests = new RemoteRequestPolicy(clock);
        await requests.SendAsync(_ => Task.FromResult(true), CancellationToken.None);
        var next = requests.SendAsync<bool>(_ => throw new AssertFailedException("Unexpected request."), cancellation.Token);
        await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => next.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Fifth request succeeds")]
    [DataRow(true, DisplayName = "Fifth 429 exhausts the retry budget")]
    public async Task SendAsync_429_UsesAllFourWaits(bool exhaust)
    {
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var reportedDelays = new List<TimeSpan>();
        using var requests = new RemoteRequestPolicy(clock, reportedDelays.Add);
        var starts = new List<long>();
        var request = requests.SendAsync(_ =>
        {
            starts.Add(clock.GetTimestamp());
            return starts.Count < 5 || exhaust
                ? Task.FromException<int>(TooManyRequests())
                : Task.FromResult(42);
        }, CancellationToken.None);

        if (exhaust)
            await Assert.ThrowsExactlyAsync<RemoteRateLimitException>(() => request);
        else
            Assert.AreEqual(42, await request);

        var expected = new[] { 30, 60, 90, 300 }.Select(seconds => TimeSpan.FromSeconds(seconds)).ToArray();
        CollectionAssert.AreEqual(expected, clock.Delays);
        CollectionAssert.AreEqual(expected, reportedDelays);
        CollectionAssert.AreEqual(new[] { 0, 30, 90, 180, 480 }.Select(seconds => TimeSpan.FromSeconds(seconds).Ticks).ToArray(), starts);
    }

    [TestMethod]
    public async Task SendAsync_Cancelled429Wait_PreservesCooldownForNextRequest()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch, autoAdvance: false);
        using var requests = new RemoteRequestPolicy(clock);
        var attempts = 0;
        var operation = requests.SendAsync(_ =>
        {
            attempts++;
            return Task.FromException<int>(TooManyRequests());
        }, cancellation.Token);
        await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(12));
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));

        var next = requests.SendAsync(_ => Task.FromResult(clock.GetTimestamp()), CancellationToken.None);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(18) }, clock.Delays);
        clock.Advance(TimeSpan.FromSeconds(18));
        Assert.AreEqual(TimeSpan.FromSeconds(30).Ticks, await next.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.AreEqual(1, attempts);
    }

    private static HttpRequestException TooManyRequests() =>
        new("Too many requests.", null, HttpStatusCode.TooManyRequests);
}
