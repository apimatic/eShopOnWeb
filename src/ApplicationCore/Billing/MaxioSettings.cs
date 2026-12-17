namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
    public string? Environment { get; set; } = "Us";
}
