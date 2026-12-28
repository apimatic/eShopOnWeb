using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

        // Refuse to start when a required part is missing or blank (never echo values).
        services.AddOptions<MaxioSettings>().Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured. Set it via user-secrets or environment.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured. Set it via user-secrets or environment.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured. Set it via user-secrets or environment.")
            .ValidateOnStart();

        // Built once when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? "", Password = "x" };
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain ?? "";
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.Timeout = TimeSpan.FromSeconds(20);      // per attempt; the whole call is bounded by SubscriptionService's budget
            options.Retry = new RetryOptions { MaxRetries = 2 };
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioGate>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
