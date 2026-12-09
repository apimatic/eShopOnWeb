using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole-call budget is in MaxioGateway

                options.Environment = string.Equals(settings.Environment, "EU", StringComparison.OrdinalIgnoreCase)
                    ? ServerEnvironment.Eu
                    : ServerEnvironment.Us;

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Override: used verbatim as the API's base address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                    options.Server.Production.Eu.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddHttpContextAccessor();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<PlanCatalog>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<AdminBillingService>();
        return services;
    }
}
