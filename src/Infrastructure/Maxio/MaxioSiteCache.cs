using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Remembers site settings (currency, invoicing architecture), which do not change while the app runs.
/// Must be registered as a singleton.
/// </summary>
public class MaxioSiteCache
{
    private readonly ConcurrentDictionary<string, SiteContract> _sites = new();

    internal bool TryGet(string baseAddress, [NotNullWhen(true)] out SiteContract? site) =>
        _sites.TryGetValue(baseAddress, out site);

    internal void Set(string baseAddress, SiteContract site) => _sites[baseAddress] = site;
}
