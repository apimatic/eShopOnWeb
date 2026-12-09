using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address, used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names every blank required key (never the values) so the host can refuse to start.</summary>
    public string[] Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add("Mindbody:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(SiteId)) problems.Add("Mindbody:SiteId is not configured");
        else if (!int.TryParse(SiteId, out _)) problems.Add("Mindbody:SiteId must be a number");
        if (string.IsNullOrWhiteSpace(Username)) problems.Add("Mindbody:Username is not configured");
        if (string.IsNullOrWhiteSpace(Password)) problems.Add("Mindbody:Password is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            problems.Add("Mindbody:BaseUrl must be an absolute http(s) URL when set");
        return problems.ToArray();
    }
}
