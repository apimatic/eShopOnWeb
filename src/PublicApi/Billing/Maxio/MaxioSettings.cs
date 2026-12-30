namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio:</c> configuration section.
/// Secrets never live in appsettings files: supply them through user-secrets (development),
/// environment variables (<c>Maxio__ApiKey</c>, …) or a secret store.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the Maxio API key (HTTP Basic user name). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are offered as plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set, used verbatim as the API base address instead of the
    /// address derived from <see cref="Subdomain"/> (EU hosting, a proxy, or a test double).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>
    /// <c>Maxio:DefaultPlanHandle</c> — optional plan handle used by <c>POST /api/subscriptions</c> when the
    /// request names no plan. When unset, the request must name one.
    /// </summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary><c>Maxio:Environment</c> — optional hosting region, <c>US</c> (default) or <c>EU</c>.</summary>
    public string? Environment { get; set; }

    /// <summary><c>Maxio:AttemptTimeoutSeconds</c> — bound on a single HTTP attempt. Default 10.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// <c>Maxio:CallBudgetSeconds</c> — total time one Maxio operation (all its attempts and retries, or one
    /// whole catalog walk) may take before the API answers. Default 30.
    /// </summary>
    public int CallBudgetSeconds { get; set; } = 30;

    /// <summary><c>Maxio:CatalogCacheSeconds</c> — how long a complete plan catalog is cached. 0 disables. Default 60.</summary>
    public int CatalogCacheSeconds { get; set; } = 60;

    internal bool IsEu => string.Equals(Environment?.Trim(), "EU", System.StringComparison.OrdinalIgnoreCase);
}
