namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Settings bound from the <c>Maxio</c> configuration section.
/// Values come from environment variables via .NET configuration / user-secrets;
/// no values are stored in the repository.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;

    public string Subdomain { get; set; } = string.Empty;

    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim API base address. When empty, the address is derived from
    /// the subdomain using the server templates declared by the Maxio OpenAPI spec.
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;
}
