using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Site settings change rarely, so they are read once per base address and kept for a while.
/// </summary>
public class MaxioSiteCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private volatile Entry? _entry;

    internal MaxioSite? Get(Uri baseAddress)
    {
        var entry = _entry;
        return entry is not null && entry.BaseAddress == baseAddress && entry.ExpiresAt > DateTimeOffset.UtcNow
            ? entry.Site
            : null;
    }

    internal void Set(Uri baseAddress, MaxioSite site) =>
        _entry = new Entry(baseAddress, site, DateTimeOffset.UtcNow.Add(Lifetime));

    private sealed record Entry(Uri BaseAddress, MaxioSite Site, DateTimeOffset ExpiresAt);
}
