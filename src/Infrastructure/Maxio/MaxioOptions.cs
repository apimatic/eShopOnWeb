using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio:" configuration section. No values are hard-coded anywhere.</summary>
public class MaxioOptions
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns a list of problems (config KEY names only, never values).</summary>
    public static string? Validate(MaxioOptions o)
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) problems.Add("Maxio:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(o.Subdomain) && string.IsNullOrWhiteSpace(o.BaseUrl)) problems.Add("Maxio:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) problems.Add("Maxio:ProductFamilyHandle is not configured");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) &&
            !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add("Maxio:BaseUrl must be an absolute http(s) URL when set");
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }
}
