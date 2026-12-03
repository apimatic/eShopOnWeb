using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, read from the "Maxio" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    /// <summary>Throws (so the host refuses to start) when a setting is missing or invalid.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it in user-secrets or the environment before starting the app.");
        }
        if (string.IsNullOrWhiteSpace(BaseUrl) && string.IsNullOrWhiteSpace(Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).");
        }
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl is not an absolute URL.");
        }
        if (!string.IsNullOrWhiteSpace(Environment)
            && !Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            && !Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        }
    }

    public bool IsEu => Environment?.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase) == true;
}
