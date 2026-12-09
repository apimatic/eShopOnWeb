using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.PublicApi.Billing;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioSetup
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // the host refuses to start when a part is missing or blank

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var us = ServerEnvironment.Us;
                var eu = ServerEnvironment.Eu;
                options.Environment = string.Equals(settings.Environment!.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? eu : us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                options.Timeout = TimeSpan.FromSeconds(20); // per attempt; the whole request is bounded by MaxioGateway
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanService>();
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
