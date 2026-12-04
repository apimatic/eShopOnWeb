namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    /// <summary>Maxio:ApiKey</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio:Subdomain</summary>
    public string? Subdomain { get; set; }

    /// <summary>Maxio:Environment (US or EU; blank means US)</summary>
    public string? Environment { get; set; }

    /// <summary>Maxio:BaseUrl - optional; used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }
}
