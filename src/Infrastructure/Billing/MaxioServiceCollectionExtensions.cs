using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Only hosts that expose billing
    /// call this, because it makes the <c>Maxio</c> settings mandatory at startup.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IBillingClaimStore, EfBillingClaimStore>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        // The callback runs once, when the client is first resolved; a changed secret needs a restart.
        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>()!))
            // The client is a singleton, so recycle pooled connections to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio takes the API key as the basic-auth user name; the password is the literal "x".
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };

        // Per attempt. The total time of a request is bounded by the billing service.
        options.Timeout = TimeSpan.FromSeconds(10);
        options.Retry = new RetryOptions { MaxRetries = 2 };

        var subdomain = settings.Subdomain ?? string.Empty;
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;

        if (settings.IsEu)
        {
            options.Environment = ServerEnvironment.Eu;
            options.Server.Production.Eu.Site = subdomain;
            options.Server.Production.Eu.BaseUrl = baseUrl ?? options.Server.Production.Eu.BaseUrl;
        }
        else
        {
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = subdomain;
            options.Server.Production.Us.BaseUrl = baseUrl ?? options.Server.Production.Us.BaseUrl;
        }
    }
}
