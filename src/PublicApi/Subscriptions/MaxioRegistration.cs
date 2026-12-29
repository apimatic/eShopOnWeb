using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioRegistration
{
    /// <summary>Binds the Maxio: section, fails startup when it is incomplete, registers the client and services.</summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(8);          // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 }; // GETs only; writes pass MaxRetries = 0 per call
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
            // request bodies carry shopper name/email: never log them
            options.Logging = options.Logging with { LogRequestBody = false };
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
