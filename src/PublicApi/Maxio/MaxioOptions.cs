namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section. Values come from
/// <c>MAXIO_API_KEY</c>, <c>MAXIO_SITE_SUBDOMAIN</c>, <c>MAXIO_DEFAULT_PRODUCT_FAMILY</c>
/// and the optional verbatim <c>Maxio:BaseUrl</c> override.
/// </summary>
public sealed class MaxioOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}
