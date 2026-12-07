namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The Mindbody settings, bound from the <c>Mindbody</c> configuration section.
/// </summary>
public sealed class StudioSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}
