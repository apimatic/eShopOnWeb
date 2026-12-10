namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>The 'Maxio:' configuration section. No values are hard-coded; they come from user-secrets or the environment.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }
}
