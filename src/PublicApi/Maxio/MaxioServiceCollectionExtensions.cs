using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the subscription service. Settings come from the "Maxio" section;
    /// the host refuses to start when ApiKey, Subdomain or ProductFamilyHandle is missing or blank.
    /// The client (and its credentials) is built once on first resolution: rotating the key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .ValidateDataAnnotations()
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey) && !string.IsNullOrWhiteSpace(s.Subdomain) && !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must all be set (non-blank).")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;   // used verbatim
                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Turns>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
