using System.Net;

namespace Generator;

internal sealed class RemoteRateLimitException(HttpRequestException cause)
    : HttpRequestException("HTTP 429 persisted after four retries.", cause, HttpStatusCode.TooManyRequests);

internal sealed class RemoteRequestPolicy(TimeProvider timeProvider, Action<TimeSpan>? reportRetry = null) : IDisposable
{
    private static readonly TimeSpan MinimumGap = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(300)];
    internal static RemoteRequestPolicy Shared { get; } = new(TimeProvider.System);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long? _lastCompleted;
    private TimeSpan _nextGap = MinimumGap;

    internal async Task<T> SendAsync<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);

        try
        {
            for (var retry = 0; ; retry++)
            {
                if (_lastCompleted is long timestamp)
                {
                    var remaining = _nextGap - timeProvider.GetElapsedTime(timestamp);

                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, timeProvider, cancellationToken);
                }

                cancellationToken.ThrowIfCancellationRequested();
                _nextGap = MinimumGap;

                try
                {
                    return await request(cancellationToken);
                }
                catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.TooManyRequests &&
                    exception is not RemoteRateLimitException)
                {
                    if (retry == RetryDelays.Length)
                        throw new RemoteRateLimitException(exception);

                    _nextGap = RetryDelays[retry];
                    reportRetry?.Invoke(_nextGap);
                }
                finally
                {
                    _lastCompleted = timeProvider.GetTimestamp();
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
