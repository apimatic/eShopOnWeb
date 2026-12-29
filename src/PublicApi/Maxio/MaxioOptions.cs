using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. No value is hard-coded; secrets come from
/// user-secrets / the host's configuration (never from the repository).
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Basic-auth username; the password is the constant "x").</summary>
    public string? ApiKey { get; set; }

    /// <summary>Site subdomain; used to derive the API address when <see cref="BaseUrl"/> is blank.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are offered as plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the list of configuration problems (key names only, never values).</summary>
    public string[] Validate()
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) problems.Add($"{SectionName}:ProductFamilyHandle is not configured");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                problems.Add($"{SectionName}:Subdomain is not configured (required when {SectionName}:BaseUrl is blank)");
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            problems.Add($"{SectionName}:BaseUrl is not an absolute http(s) URL");
        }
        return problems.ToArray();
    }
}
