using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio subscription billing. Settings come from the "Maxio" configuration section
    /// (Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, optional Maxio:BaseUrl) and the host
    /// refuses to start when a required one is missing or blank.
    /// The client is a singleton: options are captured on first resolve, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Resolved once, when the client is first created (after ValidateOnStart has passed).
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl; // used verbatim

                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds); // per attempt only
                // Request bodies carry customer personal data: never log them.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
