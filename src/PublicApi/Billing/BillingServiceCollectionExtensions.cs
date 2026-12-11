using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio Advanced Billing integration: validated <see cref="MaxioSettings"/> (the host
    /// refuses to start when a required <c>Maxio:</c> key is missing), the SDK client, the gateway and
    /// the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // The SDK registers its client as a singleton and runs this callback once, on first resolve:
        // a rotated API key takes effect after a process restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
                if (string.IsNullOrWhiteSpace(settings.ApiKey))
                {
                    // Unreachable when ValidateOnStart ran; never fall back to the SDK's own env-var credentials.
                    throw new InvalidOperationException("Maxio:ApiKey is not configured.");
                }

                options.Environment = settings.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;

                // Maxio API key as the Basic username; the password is the literal "x".
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey.Trim(), Password = "x" };

                if (!string.IsNullOrWhiteSpace(settings.Subdomain))
                {
                    options.Server.Production.Us.Site = settings.Subdomain.Trim();
                    options.Server.Production.Eu.Site = settings.Subdomain.Trim();
                }

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // Verbatim override of the derived https://{site}... address.
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl.Trim();
                }

                // Per-attempt bound; the whole-request budget is a cancellation token in SubscriptionService.
                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);

                // Customer e-mail/name travel in request bodies: never log them.
                // LoggerFactory is left null here so the extension assigns the host's ILoggerFactory,
                // which also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG environment switch.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK's HttpClient lives for the process: recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        services.AddScoped<SubscriptionService>();

        return services;
    }
}
