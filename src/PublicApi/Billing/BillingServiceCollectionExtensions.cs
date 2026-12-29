using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a required Maxio setting is missing or blank.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateDataAnnotations()
            .Validate(s => s.AttemptTimeoutSeconds > 0 && s.CallBudgetSeconds > 0, "Maxio timeouts must be positive.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Options are built once, when the client is first resolved; a rotated key needs a restart.
                var s = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds);
                options.Server.Production.Us.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Production.Us.BaseUrl = s.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
