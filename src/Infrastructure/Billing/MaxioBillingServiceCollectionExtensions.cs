using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    private static readonly string[] SensitiveLogKeys =
    [
        "sig", "signature", "access_token", "apikey", "api_key", "client_secret",
        "password", "refresh_token", "code", "assertion", "client_assertion",
        "email", "first_name", "last_name", "reference"
    ];

    public static IServiceCollection AddMaxioBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ApiKey),
                "Maxio:ApiKey is required.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.Subdomain),
                "Maxio:Subdomain is required.")
            .Validate(
                options => !string.IsNullOrWhiteSpace(options.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is required.")
            .Validate(
                options => string.IsNullOrWhiteSpace(options.BaseUrl) || IsAbsoluteHttpUri(options.BaseUrl),
                "Maxio:BaseUrl must be an absolute HTTP or HTTPS URI when supplied.")
            .ValidateOnStart();

        // Register the client explicitly so credentials, server selection, timeouts,
        // and the logger factory are all captured once, at first resolution.
        services.AddSingleton<MaxioAdvancedBillingClient>(serviceProvider =>
        {
            var settings = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(10),
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey,
                    Password = "x"
                },
                Logging = new LoggingOptions
                {
                    LoggerFactory = serviceProvider.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedKeys = SensitiveLogKeys
                }
            };

            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.Site = settings.Subdomain;
            }
            else
            {
                // The override is deliberately not trimmed, combined, or normalized.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }

            var httpClient = serviceProvider
                .GetRequiredService<IHttpClientFactory>()
                .CreateClient(ServiceCollectionExtensions.HttpClientName);

            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        // The SDK extension owns the named HttpClient. Its TryAdd singleton is a
        // no-op because the configured client above is already registered.
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioCallExecutor>();
        services.AddScoped<MaxioCustomerProvisioner>();
        services.AddScoped<ISubscriptionBillingService, MaxioBillingService>();

        return services;
    }

    private static bool IsAbsoluteHttpUri(string value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }
}
