using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names every key that is missing or blank (never the values).</summary>
    public static bool IsValid(MindbodySettings s, out string error)
    {
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(s.SiteId)) missing.Add($"{SectionName}:SiteId");
        if (string.IsNullOrWhiteSpace(s.Username)) missing.Add($"{SectionName}:Username");
        if (string.IsNullOrWhiteSpace(s.Password)) missing.Add($"{SectionName}:Password");
        if (missing.Count > 0)
        {
            error = "Mindbody settings are not configured: " + string.Join(", ", missing)
                + ". Set them with dotnet user-secrets or environment variables.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _))
        {
            error = $"{SectionName}:BaseUrl must be an absolute URL when set.";
            return false;
        }

        error = string.Empty;
        return true;
    }
}
