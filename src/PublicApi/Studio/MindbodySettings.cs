using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address, used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s, out string error)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add($"{SECTION}:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add($"{SECTION}:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add($"{SECTION}:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add($"{SECTION}:Password");
        if (missing.Count > 0)
        {
            error = "Mindbody settings missing or blank: " + string.Join(", ", missing);
            return false;
        }
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) &&
            !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
        {
            error = $"{SECTION}:BaseUrl must be an absolute http(s) URL when set";
            return false;
        }
        error = string.Empty;
        return true;
    }
}
