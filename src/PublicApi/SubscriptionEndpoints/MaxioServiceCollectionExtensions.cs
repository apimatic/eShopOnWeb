using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);

        // Host refuses to start when a required key is missing or blank (names only, never values).
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(MaxioSettings.IsValid,
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must be configured " +
                "(user-secrets or environment); Maxio:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        // The options are built once when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x" // protocol constant: Maxio ignores the password for API-key auth
                };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole-call budget is in the service
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<KeyedTurns>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
