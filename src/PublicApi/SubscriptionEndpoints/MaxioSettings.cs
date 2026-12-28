using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio" configuration section. The API key must come from user-secrets or the
/// deployment's configuration provider, never from a file in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address instead of deriving one from the subdomain.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the list of problems (key names only, never values); empty when valid.</summary>
    public static string[] Validate(MaxioSettings s)
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(s.ProductFamilyHandle)) problems.Add($"{SectionName}:ProductFamilyHandle is not configured");
        if (string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(s.Subdomain))
                problems.Add($"{SectionName}:Subdomain is not configured (required when {SectionName}:BaseUrl is not set)");
        }
        else if (!Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL");
        }
        return problems.ToArray();
    }
}
