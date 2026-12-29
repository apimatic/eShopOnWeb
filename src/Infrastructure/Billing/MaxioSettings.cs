namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section. Values come from user-secrets / environment, never from source.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}
