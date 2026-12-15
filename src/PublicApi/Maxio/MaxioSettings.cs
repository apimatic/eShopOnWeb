using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Settings bound from the <c>Maxio:</c> configuration section.
/// Values are never hard-coded; they come from configuration, user-secrets or the
/// sandbox environment variables named in the integration brief.
/// </summary>
public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static MaxioSettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new MaxioSettings();

        settings.ApiKey = FirstNonBlank(settings.ApiKey, System.Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
        settings.Subdomain = FirstNonBlank(settings.Subdomain, System.Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
        settings.Environment = FirstNonBlank(settings.Environment, System.Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT"));
        settings.BaseUrl = FirstNonBlank(settings.BaseUrl, System.Environment.GetEnvironmentVariable("MAXIO_BASE_URL"));

        return settings;
    }

    public void Validate(bool allowMissing)
    {
        if (allowMissing)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set it through user-secrets or the MAXIO_API_KEY environment variable before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it through user-secrets or the MAXIO_SITE_SUBDOMAIN environment variable before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(Environment))
        {
            throw new InvalidOperationException(
                "Maxio:Environment is not configured. Set it through user-secrets or the MAXIO_ENVIRONMENT environment variable before starting the app.");
        }
    }

    private static string? FirstNonBlank(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : (string.IsNullOrWhiteSpace(second) ? null : second);
}
