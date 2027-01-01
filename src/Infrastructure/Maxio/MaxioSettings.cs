using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>Bound from the "Maxio:" configuration section. Nothing here has a hard-coded default.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional override. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names the missing keys (never values); empty when valid.</summary>
    public string[] Validate()
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl)) problems.Add($"{SectionName}:Subdomain is not configured");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) problems.Add($"{SectionName}:ProductFamilyHandle is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add($"{SectionName}:BaseUrl is not an absolute URI");
        return problems.ToArray();
    }
}
