using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioClientRegistration
{
    /// <summary>
    /// Registers settings (validated at startup: the host refuses to boot when they are missing), the Maxio SDK client
    /// and the subscription service. The client is built once, on first resolution, from the validated settings;
    /// a rotated API key therefore needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(s => Validator.TryValidateObject(s, new ValidationContext(s), new List<ValidationResult>(), true),
                "Maxio settings are missing or invalid: need Maxio:ApiKey, Maxio:ProductFamilyHandle and Maxio:Subdomain (or Maxio:BaseUrl).")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.CONFIG_NAME).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole-call budget lives in SubscriptionService
                var server = options.Server.Production.Us;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    server.BaseUrl = settings.BaseUrl.Trim();
                else
                    server.Site = settings.Subdomain!.Trim();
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
