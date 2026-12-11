namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Binds the <c>Maxio:</c> configuration section (ApiKey, Subdomain, Environment, optional BaseUrl).
/// </summary>
public class MaxioSettings
{
    public const string SECTION_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }
}
