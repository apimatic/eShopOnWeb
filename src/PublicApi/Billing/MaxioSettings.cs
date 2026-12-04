namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; when set it is the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }
}
