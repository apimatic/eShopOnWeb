namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static string? Validate(MaxioSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return "Maxio:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(s.Subdomain) && string.IsNullOrWhiteSpace(s.BaseUrl))
            return "Maxio:Subdomain is not configured";
        if (string.IsNullOrWhiteSpace(s.Environment)) return "Maxio:Environment is not configured";
        if (!string.Equals(s.Environment.Trim(), "US", System.StringComparison.OrdinalIgnoreCase)
            && !string.Equals(s.Environment.Trim(), "EU", System.StringComparison.OrdinalIgnoreCase))
            return "Maxio:Environment must be US or EU";
        return null;
    }
}
