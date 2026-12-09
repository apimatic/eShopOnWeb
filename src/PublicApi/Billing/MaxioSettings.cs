using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the "Maxio" configuration section. No value is hard-coded:
/// in development they come from .NET user-secrets, elsewhere from configuration (Maxio__ApiKey, ...).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Fails fast (host refuses to start) when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (expected US or EU).");
        if (!string.Equals(Environment, "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
    }
}
