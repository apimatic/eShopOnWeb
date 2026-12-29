using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // The options object is built once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey ?? string.Empty,
                Password = "x" // Maxio: the API key is the username, the password is "x"
            };
            options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!; // verbatim override
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in the billing service
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<SubscriptionBillingService>();
        services.AddSingleton<ISubscriptionBilling>(sp => sp.GetRequiredService<SubscriptionBillingService>());
        return services;
    }
}
