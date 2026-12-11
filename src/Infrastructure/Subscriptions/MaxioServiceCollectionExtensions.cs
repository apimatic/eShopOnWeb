using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.Infrastructure.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt SDK timeout. The whole-operation budget is enforced in <see cref="SubscriptionService"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Binds and validates the Maxio settings (throws at startup naming the missing keys, never values),
    /// registers the SDK client as a singleton and the subscription service.
    /// Settings are captured once: a rotated key needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new MaxioSettings();
        configuration.GetSection(MaxioSettings.SectionName).Bind(settings);
        var problems = settings.Validate();
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                "Maxio configuration is invalid: " + string.Join("; ", problems) +
                ". Set them via user-secrets or environment variables (e.g. Maxio__ApiKey).");
        }

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var useEu = string.Equals(settings.Environment, "Eu", StringComparison.OrdinalIgnoreCase);
                options.Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Timeout = AttemptTimeout;
                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain;
                    options.Server.Production.Eu.Site = settings.Subdomain;
                }
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                // Request bodies carry customer PII: LogRequestBody stays off (default).
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
