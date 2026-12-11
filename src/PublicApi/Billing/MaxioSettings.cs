using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required setting is missing.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");
        if (!string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                throw new InvalidOperationException("Maxio:Subdomain is not configured (required when Maxio:BaseUrl is not set).");
        }
        else if (!Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is set but is not an absolute URL.");
        }
    }
}
