using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set, used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws when the settings cannot produce a working client (host start-up check).</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured.");
        if (!string.IsNullOrWhiteSpace(Environment)
            && !Environment.Equals("US", StringComparison.OrdinalIgnoreCase)
            && !Environment.Equals("EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL.");
    }
}
