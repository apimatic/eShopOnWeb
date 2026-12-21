namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Values bound from the <c>Maxio:</c> configuration section. The secrets come from
/// user-secrets (populated from MAXIO_API_KEY / MAXIO_SITE_SUBDOMAIN /
/// MAXIO_DEFAULT_PRODUCT_FAMILY); no value is stored in this repository.
/// </summary>
public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional absolute URL that overrides the spec's server template.</summary>
    public string? BaseUrl { get; set; }
}
