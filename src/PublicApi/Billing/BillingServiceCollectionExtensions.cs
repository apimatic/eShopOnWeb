using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of one Maxio HTTP call. The whole operation is bounded by
    /// <see cref="MaxioSubscriptionBillingService.OperationBudget"/>.</summary>
    public static readonly TimeSpan MaxioAttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, configured from the <c>Maxio</c>
    /// section (<c>Maxio:ApiKey</c>, <c>Maxio:Subdomain</c>, <c>Maxio:ProductFamilyHandle</c>,
    /// optional <c>Maxio:BaseUrl</c>). The host refuses to start when a required setting is missing.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // Our own client registration, made before AddMaxioAdvancedBillingClient so it wins that method's
        // TryAddSingleton: it builds the options from the validated settings (the SDK's configure callback has
        // no service provider). Built once, on first resolve; a rotated key takes effect on restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials
                {
                    Username = settings.ApiKey!.Trim(),
                    Password = "x",   // Maxio: the API key is the username, the password is always "x"
                },
                Timeout = MaxioAttemptTimeout,
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };

            if (!string.IsNullOrWhiteSpace(settings.Subdomain))
            {
                options.Server.Production.Us.Site = settings.Subdomain.Trim();
            }

            if (settings.HasBaseUrlOverride)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();   // used verbatim
            }

            // Customer names and emails travel in request bodies: never log bodies or headers. Assigning the
            // LoggerFactory explicitly also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG override.
            options.Logging = options.Logging with
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            };

            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });

        // Registers the SDK's named HttpClient (infinite HttpClient.Timeout; options.Timeout bounds attempts).
        // The client itself is a singleton, so recycle pooled connections to pick up DNS changes.
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddMemoryCache();
        services.TryAddSingleton<KeyedTurns>();
        services.TryAddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        services.TryAddScoped<ShopperIdentityResolver>();
        return services;
    }
}
