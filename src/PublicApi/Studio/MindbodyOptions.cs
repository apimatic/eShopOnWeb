using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The <c>Mindbody:</c> configuration section. Values come from configuration only (user-secrets in
/// development, environment variables elsewhere); nothing is hard-coded.
/// </summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodyOptions o, out string error)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) missing.Add("Mindbody:ApiKey");
        if (string.IsNullOrWhiteSpace(o.SiteId)) missing.Add("Mindbody:SiteId");
        if (string.IsNullOrWhiteSpace(o.Username)) missing.Add("Mindbody:Username");
        if (string.IsNullOrWhiteSpace(o.Password)) missing.Add("Mindbody:Password");
        if (missing.Count > 0)
        {
            error = "Missing Mindbody settings: " + string.Join(", ", missing);
            return false;
        }
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
        {
            error = "Mindbody:BaseUrl is not an absolute URL.";
            return false;
        }
        error = string.Empty;
        return true;
    }
}
