namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Settings for the Maxio Advanced Billing integration. Values are bound from
/// the <c>Maxio</c> configuration section (Development values come from
/// .NET user-secrets, never from files in this repository).
/// </summary>
public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;

    /// <summary>
    /// Optional verbatim base URL override. When set, the API base address is
    /// taken from here instead of being derived from <see cref="Subdomain"/>.
    /// </summary>
    public string? BaseUrl { get; set; }
}
