namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Settings bound from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string Environment { get; set; } = "US";
    public string? BaseUrl { get; set; }
}
