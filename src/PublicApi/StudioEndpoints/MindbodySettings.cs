namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// Bound from the "Mindbody" configuration section. No value is hard-coded anywhere;
/// development values live in .NET user-secrets, deployments supply them as configuration.
/// </summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}
