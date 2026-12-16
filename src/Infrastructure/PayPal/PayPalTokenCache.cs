using System;
using System.Threading;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public class PayPalTokenCache
{
    public SemaphoreSlim Semaphore { get; } = new(1, 1);
    public string? AccessToken { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }

    public bool TryGetToken(out string token)
    {
        if (!string.IsNullOrEmpty(AccessToken) && DateTimeOffset.UtcNow < ExpiresAt)
        {
            token = AccessToken!;
            return true;
        }

        token = string.Empty;
        return false;
    }

    public void SetToken(string accessToken, long expiresInSeconds)
    {
        AccessToken = accessToken;
        var lifetime = TimeSpan.FromSeconds(Math.Max(30, expiresInSeconds));
        var safetyMargin = TimeSpan.FromSeconds(Math.Min(60, lifetime.TotalSeconds / 4));
        ExpiresAt = DateTimeOffset.UtcNow.Add(lifetime - safetyMargin);
    }
}
