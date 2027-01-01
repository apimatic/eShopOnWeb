using System;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioRateLimit
{
    private long _resumeAt;

    public SemaphoreSlim Slots { get; } = new(4, 4);
    public DateTimeOffset ResumeAt => DateTimeOffset.FromUnixTimeSeconds(Volatile.Read(ref _resumeAt));

    public void PauseUntil(DateTimeOffset resumeAt)
    {
        var seconds = resumeAt.ToUnixTimeSeconds();
        var previous = Volatile.Read(ref _resumeAt);
        while (seconds > previous)
        {
            var observed = Interlocked.CompareExchange(ref _resumeAt, seconds, previous);
            if (observed == previous)
            {
                return;
            }

            previous = observed;
        }
    }
}
