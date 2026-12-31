using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Keeps the site's currency and invoicing architecture, which rarely change. Register as a singleton.
/// </summary>
public class MaxioSiteCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private volatile Entry? _entry;

    internal MaxioSite? Get() => _entry is { } entry && entry.ExpiresAt > DateTimeOffset.UtcNow ? entry.Site : null;

    internal void Set(MaxioSite site) => _entry = new Entry(site, DateTimeOffset.UtcNow.Add(Lifetime));

    private sealed record Entry(MaxioSite Site, DateTimeOffset ExpiresAt);
}
