using System;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;

namespace Microsoft.eShopWeb.PublicApi;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds Maxio:* settings (validated on start: the host refuses to boot when a key is missing),
    /// registers the singleton SDK client and the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => MaxioSettings.Validate(s) is null, "Invalid Maxio settings.")
            .ValidateOnStart();

        // Fail fast with a message naming the key (never the value) before the host serves anything.
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        var problem = MaxioSettings.Validate(settings);
        if (problem is not null)
            throw new InvalidOperationException(problem + " Set it via user-secrets, environment or a secret store.");

        // Options are built once when the client is first resolved: rotating the key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = MaxioSubscriptionService.AttemptTimeout;   // per attempt; the call budget lives in the service
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
        });

        services.AddSingleton<KeyedTurns>();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
