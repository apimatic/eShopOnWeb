using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        // Fail fast: the host refuses to start with missing or malformed Maxio settings.
        settings.EnsureValid();

        services.AddSingleton(settings);

        // Options are built once, when the singleton client is first resolved; rotating the key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ResolveEnvironment();
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(30);   // per attempt; the whole-call budget is enforced by the service

            var us = options.Server.Production.Us;
            var eu = options.Server.Production.Eu;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // used verbatim as the API's base address
                us.BaseUrl = settings.BaseUrl!;
                eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                us.Site = settings.Subdomain!;
                eu.Site = settings.Subdomain!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<ClaimStore>();
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
