using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the "Maxio:" configuration section.
/// Nothing here has a default that points at a real site or catalog.
/// </summary>
public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional selector for the Maxio region: "US" (default) or "EU".</summary>
    public string? Environment { get; set; }

    /// <summary>
    /// Optional: collection method sent on subscribe — remittance (default; Relationship Invoicing sites),
    /// invoice (legacy Statements sites), automatic or prepaid.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    public bool IsEu => string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Maps the MAXIO_* environment variables onto the Maxio: keys, without overriding a value
    /// that is already configured (user-secrets, Maxio__* variables, appsettings).
    /// </summary>
    public static void AddEnvironmentVariableFallbacks(IConfigurationBuilder builder, IConfiguration current)
    {
        var map = new (string Key, string Variable)[]
        {
            ("ApiKey", "MAXIO_API_KEY"),
            ("Subdomain", "MAXIO_SITE_SUBDOMAIN"),
            ("ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY"),
            ("Environment", "MAXIO_ENVIRONMENT"),
        };
        var values = new Dictionary<string, string?>();
        foreach (var (key, variable) in map)
        {
            var configKey = $"{SectionName}:{key}";
            var env = System.Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(current[configKey]) && !string.IsNullOrWhiteSpace(env))
            {
                values[configKey] = env;
            }
        }
        if (values.Count > 0)
        {
            builder.AddInMemoryCollection(values);
        }
    }

    /// <summary>Throws at startup, naming the missing key (never its value).</summary>
    public void Validate()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{SectionName}:ApiKey");
        if (string.IsNullOrWhiteSpace(Subdomain)) missing.Add($"{SectionName}:Subdomain");
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) missing.Add($"{SectionName}:ProductFamilyHandle");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio configuration is incomplete. Set: " + string.Join(", ", missing) +
                " (user-secrets or environment variables).");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{SectionName}:BaseUrl must be an absolute URL when set.");
        }

        if (!string.IsNullOrWhiteSpace(Environment) &&
            !string.Equals(Environment, "US", StringComparison.OrdinalIgnoreCase) && !IsEu)
        {
            throw new InvalidOperationException($"{SectionName}:Environment must be US or EU.");
        }
    }
}
