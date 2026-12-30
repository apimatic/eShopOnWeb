using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a required setting is missing or invalid. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it via user-secrets or environment (Maxio__ApiKey).");
        if (string.IsNullOrWhiteSpace(Subdomain))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it via user-secrets or environment (Maxio__Subdomain).");
        if (string.IsNullOrWhiteSpace(Environment))
            throw new InvalidOperationException("Maxio:Environment is not configured (US or EU).");
        if (!IsUs && !IsEu)
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(BaseUrl)
            && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");
    }

    public bool IsUs => string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase);
    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}
