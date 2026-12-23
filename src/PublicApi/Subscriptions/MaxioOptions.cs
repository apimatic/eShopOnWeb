namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio connection settings. Values are supplied through the Maxio configuration section.
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    public string? BaseUrl { get; set; }
}
