using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio:" configuration section. Secrets (ApiKey) come from user-secrets / environment,
/// never from files in the repository.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio API key (HTTP Basic username; the password is the constant "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain, e.g. the "xyz" in https://xyz.chargify.com.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered to shoppers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional API base address override; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when required settings are missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or environment before starting the app.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
    }
}
