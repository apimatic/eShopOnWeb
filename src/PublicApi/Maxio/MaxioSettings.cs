using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Maxio settings bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var s = new MaxioSettings
        {
            ApiKey = configuration[$"{SECTION}:ApiKey"],
            Subdomain = configuration[$"{SECTION}:Subdomain"],
            Environment = configuration[$"{SECTION}:Environment"],
            BaseUrl = configuration[$"{SECTION}:BaseUrl"],
        };
        s.Validate();
        return s;
    }

    /// <summary>Fail fast: the host refuses to start with missing Maxio settings.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured (set it with dotnet user-secrets).");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured (set it with dotnet user-secrets).");
        if (!string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
    }
}
