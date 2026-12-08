using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Settings of the Maxio billing integration, read from the "Maxio:" configuration section.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API's base address.</summary>
    public string? BaseUrl { get; set; }

    public bool UseEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    /// <summary>Throws when a required setting is missing, so the host refuses to start. Never echoes values.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is not configured. Set it with user-secrets or your secret store.");
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            throw new InvalidOperationException("Maxio:Subdomain is not configured. Set it with user-secrets or your secret store.");
        if (!string.IsNullOrWhiteSpace(Environment)
            && !string.Equals(Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be US or EU.");
    }

    public static MaxioSettings From(IConfiguration configuration)
        => configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
}
