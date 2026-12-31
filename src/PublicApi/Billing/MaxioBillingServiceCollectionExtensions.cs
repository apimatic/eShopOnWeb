using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, configured from the <c>Maxio</c>
    /// section. Requires the catalog context to be registered.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);

        services.AddOptions<MaxioOptions>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMaxioAdvancedBillingClient(client => Configure(client, section.Get<MaxioOptions>()!))
            // The SDK logs each call with its query values masked; HttpClient's own logging would not mask them.
            .RemoveAllLoggers()
            // The client lives as long as the app, so connections are recycled to keep picking up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions client, MaxioOptions settings)
    {
        // Maxio takes the API key as the user name; the password is the literal "x".
        client.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };

        client.Environment = ServerEnvironment.Us;
        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            client.Server.Production.Us.Site = settings.Subdomain;
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            client.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        client.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole request is bounded by the caller
        client.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };

        // Request bodies carry shoppers' names and addresses.
        client.Logging = new LoggingOptions
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false
        };
    }
}
