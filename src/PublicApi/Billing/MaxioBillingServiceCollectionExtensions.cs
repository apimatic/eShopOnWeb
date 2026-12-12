using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, bound from the <c>Maxio:</c> section.
    /// The host refuses to start when a required <c>Maxio:</c> key is missing.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The SDK client is a singleton; its options are built once, on first resolve, so a rotated
        // Maxio:ApiKey takes effect after a restart. ValidateOnStart above guarantees the values exist.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();

                options.BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey ?? string.Empty,
                    Password = "x", // Maxio: the API key is the username, the password is the literal "x"
                };

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Explicit override: used verbatim whichever environment is selected.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }

                options.Timeout = settings.AttemptTimeout; // per attempt; the whole operation is bounded by OperationBudget
                // Request/customer bodies carry personal data (name, email): never log bodies or headers.
                // LoggerFactory is left for the extension to fill from the container, which also disarms
                // the SDK's environment-variable logger.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton holding one HttpClient: recycle connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioSiteProfile>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }
}
