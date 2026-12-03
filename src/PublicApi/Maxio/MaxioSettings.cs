using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        // Fail fast: refuse to start rather than discover this on the first call.
        if (string.IsNullOrWhiteSpace(s.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(s.Subdomain) && string.IsNullOrWhiteSpace(s.BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set).");
        if (!string.Equals(s.Environment, "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(s.Environment, "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment is not configured; it must be US or EU.");
        return s;
    }

    public bool IsEu => string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase);
}
