namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Values bound from configuration. The four Maxio settings are bound from the
/// "Maxio" section using exactly these keys: ApiKey, Subdomain, ProductFamilyHandle,
/// and BaseUrl. Region is a separate value read from MAXIO_ENVIRONMENT and is only
/// used to choose the default API host when BaseUrl is not supplied.
/// </summary>
public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }

    public string? Subdomain { get; set; }

    public string? ProductFamilyHandle { get; set; }

    public string? BaseUrl { get; set; }

    public string? Region { get; set; }
}
