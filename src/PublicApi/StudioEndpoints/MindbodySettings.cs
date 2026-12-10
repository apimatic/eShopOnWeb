namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The <c>Mindbody:</c> configuration section. Nothing here has a default value:
/// the values come from user-secrets / environment configuration.
/// </summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }
}
