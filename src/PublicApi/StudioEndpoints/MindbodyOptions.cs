using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The "Mindbody" configuration section. Values are never hard-coded: they come from user-secrets,
/// environment variables (Mindbody__ApiKey ...) or any other configuration source.
/// </summary>
public class MindbodyOptions
{
    public const string SECTION = "Mindbody";

    public string ApiKey { get; set; } = string.Empty;
    public string SiteId { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;

    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodyOptions o) =>
        !string.IsNullOrWhiteSpace(o.ApiKey)
        && !string.IsNullOrWhiteSpace(o.SiteId)
        && !string.IsNullOrWhiteSpace(o.Username)
        && !string.IsNullOrWhiteSpace(o.Password);

    public static string Describe(MindbodyOptions o)
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        return "Missing Mindbody settings: " + string.Join(", ", missing);
    }
}
