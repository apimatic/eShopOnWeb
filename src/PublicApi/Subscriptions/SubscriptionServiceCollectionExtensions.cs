using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionServiceCollectionExtensions
{
    /// <summary>
    /// Binds the "Maxio:" section, refuses to start when it is unusable, and registers one
    /// long-lived Maxio client plus the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();   // fail fast at startup, naming the key (never the value)

        services.Configure<MaxioSettings>(section);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Basic auth: the API key is the username; the password is the protocol constant "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();   // verbatim override
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Timeout = TimeSpan.FromSeconds(15);   // per attempt; the whole-call budget is enforced by the service
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
