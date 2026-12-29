using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: the host refuses to start when a required Maxio value is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => s.MissingKeys().Count == 0,
                "Maxio configuration is incomplete; set Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle (user-secrets or environment).")
            .ValidateOnStart();

        // Options are built once, when the singleton client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(o =>
            {
                o.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? "", Password = "x" };
                o.Environment = ServerEnvironment.Us;
                o.Server.Production.Us.Site = settings.Subdomain ?? "";
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    o.Server.Production.Us.BaseUrl = settings.BaseUrl; // verbatim override
                o.Timeout = TimeSpan.FromSeconds(15); // per attempt; the call budget is enforced in SubscriptionService
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<SubscriptionCoordinator>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
