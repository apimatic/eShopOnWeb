using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

public static class MaxioBillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        BindEnvironmentVariable(configuration, "MAXIO_API_KEY", "Maxio:ApiKey");
        BindEnvironmentVariable(configuration, "MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain");
        BindEnvironmentVariable(configuration, "MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle");

        var regionValue = configuration["MAXIO_ENVIRONMENT"];
        var environment = regionValue?.Trim().ToLowerInvariant() switch
        {
            "us" => ServerEnvironment.Us,
            "eu" => ServerEnvironment.Eu,
            _ => throw new InvalidOperationException(
                "MAXIO_ENVIRONMENT must be configured as 'us' or 'eu'.")
        };

        services.AddOptions<MaxioBillingSettings>()
            .Bind(configuration.GetSection(MaxioBillingSettings.SectionName))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey),
                "Maxio:ApiKey must be configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain),
                "Maxio:Subdomain must be configured.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle must be configured.")
            .Validate(settings => IsValidBaseUrl(settings.BaseUrl),
                "Maxio:BaseUrl must be an absolute HTTP or HTTPS URL when configured.")
            .ValidateOnStart();

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioBillingSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = environment,
                Timeout = TimeSpan.FromSeconds(10),
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                if (environment == ServerEnvironment.Us)
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Eu.Site = settings.Subdomain;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
            }
            else if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.Site = settings.Subdomain;
            }
            else
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddScoped<MaxioSubscriptionService>();

        return services;
    }

    private static void BindEnvironmentVariable(
        IConfiguration configuration,
        string environmentVariableName,
        string configurationKey)
    {
        if (!string.IsNullOrWhiteSpace(configuration[configurationKey]))
        {
            return;
        }

        var value = Environment.GetEnvironmentVariable(environmentVariableName);
        if (!string.IsNullOrWhiteSpace(value))
        {
            configuration[configurationKey] = value;
        }
    }

    private static bool IsValidBaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        var candidate = value.Replace("{site}", "site", StringComparison.Ordinal);
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
