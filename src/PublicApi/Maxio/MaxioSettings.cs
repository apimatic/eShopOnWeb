using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the reasons these settings cannot start the app (names only, never values).</summary>
    public string[] Validate()
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey))
            problems.Add("Maxio:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(Subdomain))
            problems.Add("Maxio:Subdomain is not configured");
        if (!string.IsNullOrWhiteSpace(Environment) && !TryParseEnvironment(Environment, out _))
            problems.Add("Maxio:Environment must be 'US' or 'EU'");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("Maxio:BaseUrl must be an absolute URL when set");
        return problems.ToArray();
    }

    public static bool TryParseEnvironment(string? value, out bool isEu)
    {
        isEu = false;
        if (string.IsNullOrWhiteSpace(value)) return true;
        switch (value.Trim().ToUpperInvariant())
        {
            case "US": return true;
            case "EU": isEu = true; return true;
            default: return false;
        }
    }
}
