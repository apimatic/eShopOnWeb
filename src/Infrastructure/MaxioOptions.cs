namespace Microsoft.eShopWeb.Infrastructure;

/// <summary>
/// Maxio Advanced Billing connection settings, bound from the "Maxio" configuration section
/// (environment variables / .NET user-secrets in development — values never live in the repo).
/// </summary>
public class MaxioOptions
{
    /// <summary>Maxio (Chargify) API key — the Basic-auth username. Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain (e.g. the sandbox site). Drives https://{subdomain}.chargify.com. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family that holds the subscribable plans. Required.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address instead of deriving one from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional SDK environment ("Us" (default) or "Eu"). The API declares no sandbox environment; sandbox sites are reached by subdomain.</summary>
    public string? Environment { get; set; }
}