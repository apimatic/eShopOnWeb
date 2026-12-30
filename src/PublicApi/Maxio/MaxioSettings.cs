using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio" configuration section. Values come from user-secrets / environment
/// (Maxio__ApiKey, ...) - never from appsettings.json.
/// </summary>
public class MaxioSettings
{
    public const string SECTION_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the problems with these settings (names the key, never the value).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
            problems.Add($"{SECTION_NAME}:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            problems.Add($"{SECTION_NAME}:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            problems.Add($"{SECTION_NAME}:Subdomain is not configured (required unless {SECTION_NAME}:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add($"{SECTION_NAME}:BaseUrl is not an absolute URL.");
        return problems;
    }
}
