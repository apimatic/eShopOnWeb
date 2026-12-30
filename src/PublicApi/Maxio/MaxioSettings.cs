namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. Nothing here has a default value: each deployment supplies its own.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    /// <summary>Maxio (Chargify) API key. Sent as the Basic-auth username.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans are offered.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws if a required setting is missing. Never echoes a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new System.InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets, environment or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new System.InvalidOperationException("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            throw new System.InvalidOperationException("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !System.Uri.TryCreate(BaseUrl, System.UriKind.Absolute, out _))
            throw new System.InvalidOperationException("Maxio:BaseUrl is not a valid absolute URL.");
    }
}
