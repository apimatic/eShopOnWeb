using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the <see cref="IBillingGateway"/>, configured from the
    /// <c>Maxio</c> section. The host refuses to start when required settings are missing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();

        // Runs once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options => Configure(options,
                configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings()))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton, so recycle connections to pick up DNS changes.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio takes the API key as the user name and the literal "x" as the password.
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
        options.Environment = ServerEnvironment.Us;

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain;
        }

        // Per attempt; the whole request is bounded by the subscription service.
        options.Timeout = TimeSpan.FromSeconds(10);

        // Applies to reads. Creates turn retries off on the call itself.
        options.Retry = new RetryOptions { MaxRetries = 2 };

        // Bodies carry customer names and email addresses.
        options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
    }
}
