namespace Microsoft.eShopWeb.ApplicationCore;

/// <summary>
/// Configuration for the Maxio Advanced Billing integration.
/// Values are bound from the <c>Maxio</c> configuration section; never commit real values.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Basic-auth API key. Paired with the literal password "x" by the Maxio API.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Advanced Billing site subdomain, used to derive the default API base address.</summary>
    public string Subdomain { get; set; } = string.Empty;

    /// <summary>Handle of the product family that contains the subscribable plans.</summary>
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>Optional absolute base-address override. When set, it is used verbatim.</summary>
    public string BaseUrl { get; set; } = string.Empty;
}
