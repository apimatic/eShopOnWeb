using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public bool UseEu => string.Equals((Environment ?? string.Empty).Trim(), "eu", StringComparison.OrdinalIgnoreCase);

    public static bool IsKnownEnvironment(string? env)
    {
        var e = (env ?? string.Empty).Trim().ToLowerInvariant();
        return e is "us" or "eu" or "production" or "sandbox" or "test";
    }

    /// <summary>Returns a message naming the missing/invalid key (never its value), or null when valid.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return "Maxio:ApiKey is not configured.";
        if (string.IsNullOrWhiteSpace(Environment)) return "Maxio:Environment is not configured.";
        if (!IsKnownEnvironment(Environment)) return "Maxio:Environment must be one of us, eu, production, sandbox, test.";
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            return "Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).";
        return null;
    }
}
