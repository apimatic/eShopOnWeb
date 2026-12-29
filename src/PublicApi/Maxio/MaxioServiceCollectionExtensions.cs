using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio SDK client (one singleton, built when first resolved: a rotated key needs a restart)
    /// and the subscription service. Settings are validated on host start: a missing/blank value refuses to boot.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(MaxioSettings.IsValid,
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must be configured (non-blank); " +
                "Maxio:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
            options.Timeout = TimeSpan.FromSeconds(10);               // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };      // reads only; writes pass MaxRetries = 0
            options.Logging = options.Logging with { LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<SubscriptionTurns>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
