using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio settings, bound from the "Maxio" configuration section.
/// Values come from configuration (user-secrets / environment), never from files in the repository.
/// </summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }

    /// <summary>Optional override: used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) missing.Add("Maxio:Subdomain");
        if (string.IsNullOrWhiteSpace(settings.Environment)) missing.Add("Maxio:Environment");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Missing Maxio configuration: " + string.Join(", ", missing) +
                ". Set them with dotnet user-secrets or environment variables before starting.");
        }

        if (!string.Equals(settings.Environment, "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.Environment, "EU", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute URL when set.");
        }

        return settings;
    }
}
