using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

public static class MaxioBillingRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioBillingSettings.SectionName).Get<MaxioBillingSettings>()
            ?? throw new InvalidOperationException("The Maxio configuration section is required.");

        ValidateSettings(settings);
        var environment = ResolveEnvironment(configuration["MAXIO_ENVIRONMENT"]);

        services.AddOptions<MaxioBillingSettings>()
            .Bind(configuration.GetSection(MaxioBillingSettings.SectionName))
            .Validate(static value => !string.IsNullOrWhiteSpace(value.ApiKey), "Maxio:ApiKey is required.")
            .Validate(static value => !string.IsNullOrWhiteSpace(value.Subdomain), "Maxio:Subdomain is required.")
            .Validate(static value => !string.IsNullOrWhiteSpace(value.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(static value => value.BaseUrl is null || !string.IsNullOrWhiteSpace(value.BaseUrl), "Maxio:BaseUrl must be non-empty when supplied.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x"
            };
            options.Environment = environment;
            if (settings.BaseUrl is null)
            {
                if (environment == ServerEnvironment.Us)
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
                else
                {
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
            }
            else if (environment == ServerEnvironment.Us)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        }).ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        return services;
    }

    private static void ValidateSettings(MaxioBillingSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            throw new InvalidOperationException("Maxio:Subdomain is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        }

        if (settings.BaseUrl is not null && string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be non-empty when supplied.");
        }
    }

    private static ServerEnvironment ResolveEnvironment(string? value) => value?.ToUpperInvariant() switch
    {
        "US" => ServerEnvironment.Us,
        "EU" => ServerEnvironment.Eu,
        _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must be set to US or EU.")
    };
}
