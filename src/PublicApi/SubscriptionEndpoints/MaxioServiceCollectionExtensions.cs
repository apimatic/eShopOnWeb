using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptionBilling(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.Subdomain), "Maxio:Subdomain is required.")
            .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(settings => settings.BaseUrl is null || Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl must be an absolute URL when configured.")
            .ValidateOnStart();

        var environment = ReadServerEnvironment(configuration["MAXIO_ENVIRONMENT"]);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = environment;
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x"
                };
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 1 };
                options.Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false
                };

                if (settings.BaseUrl is not null)
                {
                    if (environment == ServerEnvironment.Eu)
                    {
                        options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                    }
                    else
                    {
                        options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    }
                }
                else if (environment == ServerEnvironment.Eu)
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioSubscriptionBillingService>();
        return services;
    }

    private static ServerEnvironment ReadServerEnvironment(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        null or "" or "US" => ServerEnvironment.Us,
        "EU" => ServerEnvironment.Eu,
        _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must select a supported Maxio region (US or EU).")
    };
}
