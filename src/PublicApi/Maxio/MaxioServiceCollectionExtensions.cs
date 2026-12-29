using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client and the subscription services. The host refuses to start when the
    /// Maxio settings are missing or blank.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(MaxioSettings.IsValid,
                "Maxio:ApiKey and Maxio:ProductFamilyHandle are required, plus Maxio:Subdomain (or Maxio:BaseUrl). " +
                "Set them with user-secrets, environment variables or your secret store.")
            .ValidateOnStart();

        // Built once when the singleton client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = new MaxioSettings();
                configuration.GetSection(MaxioSettings.CONFIG_NAME).Bind(settings);

                options.Environment = ServerEnvironment.Us;
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; whole-call budgets are in MaxioGateway
                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!,
                    Password = "x", // Maxio protocol constant: the password is always "x"
                };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                else
                    options.Server.Production.Us.Site = settings.Subdomain!.Trim();

                // Customer writes carry name/email: never log bodies/headers.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Turns>();
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
