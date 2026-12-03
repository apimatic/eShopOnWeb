using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the problems with the settings (names only, never values).</summary>
    public static IEnumerable<string> Validate(MindbodySettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) yield return "Mindbody:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(s.SiteId)) yield return "Mindbody:SiteId is not configured";
        else if (!int.TryParse(s.SiteId, out _)) yield return "Mindbody:SiteId must be a number";
        if (string.IsNullOrWhiteSpace(s.Username)) yield return "Mindbody:Username is not configured";
        if (string.IsNullOrWhiteSpace(s.Password)) yield return "Mindbody:Password is not configured";
        if (!string.IsNullOrWhiteSpace(s.BaseUrl)
            && !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            yield return "Mindbody:BaseUrl must be an absolute http(s) address";
    }
}
