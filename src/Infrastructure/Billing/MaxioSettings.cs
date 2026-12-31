namespace Microsoft.eShopWeb.Infrastructure.Billing;

public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used as the API base address instead of one derived from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}
