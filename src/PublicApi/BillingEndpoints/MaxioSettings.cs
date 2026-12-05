using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>
/// Settings bound from the "Maxio:" configuration section (user-secrets locally, environment elsewhere).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Reads and validates the section; the host refuses to start when a required value is missing.</summary>
    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = new MaxioSettings
        {
            ApiKey = configuration[$"{SectionName}:ApiKey"],
            Subdomain = configuration[$"{SectionName}:Subdomain"],
            Environment = configuration[$"{SectionName}:Environment"],
            BaseUrl = configuration[$"{SectionName}:BaseUrl"]
        };

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' is missing or blank.");
        if (!string.Equals(settings.Environment.Trim(), "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.Environment.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be US or EU.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("Configuration value 'Maxio:BaseUrl' is not an absolute URL.");

        return settings;
    }
}
