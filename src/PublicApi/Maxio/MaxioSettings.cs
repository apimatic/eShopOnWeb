using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the <c>Maxio:</c> configuration section. Nothing here has a built-in value:
/// the same build must run against any Maxio site and any product family.
/// </summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (Basic-auth username). Supply via user-secrets or the deployment's secret store.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this application offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address instead of one derived from <see cref="Subdomain"/>.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional Maxio region: "US" (default) or "EU".</summary>
    public string? Environment { get; set; }

    /// <summary>Returns the list of problems with the settings (never including values).</summary>
    public string[] Validate()
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain)) problems.Add($"{SectionName}:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) problems.Add($"{SectionName}:ProductFamilyHandle is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add($"{SectionName}:BaseUrl must be an absolute URI when set");
        if (!string.IsNullOrWhiteSpace(Environment)
            && !Environment.Equals("US", StringComparison.OrdinalIgnoreCase)
            && !Environment.Equals("EU", StringComparison.OrdinalIgnoreCase))
            problems.Add($"{SectionName}:Environment must be US or EU when set");
        return problems.ToArray();
    }
}
