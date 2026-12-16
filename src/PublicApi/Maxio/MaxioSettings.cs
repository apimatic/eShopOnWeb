namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The Maxio settings, bound from the <c>Maxio:</c> configuration section.
/// </summary>
public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string Environment { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }
}
