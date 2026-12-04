using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static IReadOnlyList<string> Validate(MindbodySettings s)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(s.SiteId)) problems.Add($"{SectionName}:SiteId is not configured");
        if (string.IsNullOrWhiteSpace(s.Username)) problems.Add($"{SectionName}:Username is not configured");
        if (string.IsNullOrWhiteSpace(s.Password)) problems.Add($"{SectionName}:Password is not configured");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl)
            && !(Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL when set");
        return problems;
    }
}
