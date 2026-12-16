using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Binds the <c>Maxio:</c> configuration section, validates it at startup, and
/// registers the Maxio Advanced Billing client.
/// </summary>
public static class MaxioConfiguration
{
    public const string SectionName = "Maxio";

    public static MaxioSettings LoadSettings(IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(SectionName).Bind(settings);

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            settings.ApiKey = Environment.GetEnvironmentVariable("MAXIO_API_KEY") ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            settings.Subdomain = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN") ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(settings.Environment))
        {
            settings.Environment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT") ?? string.Empty;
        }

        return settings;
    }

    public static ServerEnvironment Validate(MaxioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio:ApiKey is not configured. Set Maxio:ApiKey (user-secrets or environment) before starting the app.");
        }

        if (string.IsNullOrWhiteSpace(settings.Environment))
        {
            throw new InvalidOperationException(
                "Maxio:Environment is not configured. Set it to US or EU before starting the app.");
        }

        var environment = ParseEnvironment(settings.Environment)
            ?? throw new InvalidOperationException(
                "Maxio:Environment must be US or EU.");

        if (string.IsNullOrWhiteSpace(settings.Subdomain) && string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            throw new InvalidOperationException(
                "Maxio:Subdomain is not configured. Set it (or Maxio:BaseUrl) before starting the app.");
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl)
            && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUri)
                || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps)))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
        }

        return environment;
    }

    public static ServerEnvironment? ParseEnvironment(string? value)
    {
        if (string.Equals(value, "US", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Us;
        }

        if (string.Equals(value, "EU", StringComparison.OrdinalIgnoreCase))
        {
            return ServerEnvironment.Eu;
        }

        return null;
    }

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, MaxioSettings settings)
    {
        var environment = ParseEnvironment(settings.Environment)
            ?? throw new InvalidOperationException("Maxio:Environment must be US or EU.");

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey,
                Password = "x"
            };
            options.Environment = environment;
            options.Timeout = TimeSpan.FromSeconds(30);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false };

            if (environment == ServerEnvironment.Eu)
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Eu.Site = settings.Subdomain;
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return services;
    }
}
