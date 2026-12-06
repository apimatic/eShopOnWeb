namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section. No value is hard-coded; see appsettings (names only) and user-secrets.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}
