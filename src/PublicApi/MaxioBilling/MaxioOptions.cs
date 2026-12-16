using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }

    public bool IsEu =>
        string.Equals(Environment, "EU", StringComparison.OrdinalIgnoreCase);

    public static void ApplyEnvironmentFallback(IConfiguration configuration)
    {
        SetIfMissing(configuration, $"{SectionName}:ApiKey", "MAXIO_API_KEY");
        SetIfMissing(configuration, $"{SectionName}:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        SetIfMissing(configuration, $"{SectionName}:Environment", "MAXIO_ENVIRONMENT");
    }

    private static void SetIfMissing(IConfiguration configuration, string key, string environmentVariable)
    {
        if (!string.IsNullOrWhiteSpace(configuration[key]))
        {
            return;
        }

        var value = System.Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            configuration[key] = value;
        }
    }

    public static void Validate(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it from the MAXIO_API_KEY environment variable or user-secrets before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(options.Environment))
        {
            throw new InvalidOperationException(
                "Maxio:Environment is not configured. Set it from the MAXIO_ENVIRONMENT environment variable or user-secrets before starting the app.");
        }

        if (!string.Equals(options.Environment, "US", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(options.Environment, "EU", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Maxio:Environment must be US or EU.");
        }

        if (string.IsNullOrWhiteSpace(options.BaseUrl) && string.IsNullOrWhiteSpace(options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it from the MAXIO_SITE_SUBDOMAIN environment variable or user-secrets, or set Maxio:BaseUrl to override the API base address.");
        }
    }
}
