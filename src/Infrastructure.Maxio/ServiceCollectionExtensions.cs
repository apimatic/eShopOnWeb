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

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the subscription billing system. The host refuses to start when the
    /// <c>Maxio</c> settings are incomplete.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();
        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .ValidateOnStart();

        // Runs once, when the client is first resolved.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioOptions>() ?? new MaxioOptions()))
            // The client is a singleton, so recycle pooled connections to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionBillingGateway, MaxioBillingGateway>();
        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioOptions settings)
    {
        options.BasicAuth = new BasicAuthCredentials
        {
            Username = settings.ApiKey!,
            Password = "x"
        };

        options.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
        }
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
        }

        // Per attempt. Whole calls are bounded by the gateway, and writes turn retries off.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

        // Request bodies carry shopper names and email addresses.
        options.Logging = options.Logging with { LogRequestBody = false };
    }
}
