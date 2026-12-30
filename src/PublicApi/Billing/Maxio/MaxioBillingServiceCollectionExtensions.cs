using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings come from the <c>Maxio:</c> section and
    /// are validated when the host starts: a missing or malformed setting stops the app before it serves a request.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        // The SDK client is a singleton built on first resolve. Its options are captured once: a rotated API key
        // takes effect after a process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value; // throws if invalid (also checked at start)
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildClientOptions(settings, sp.GetRequiredService<ILoggerFactory>()));
        });

        // The SDK's own named HttpClient: no client-level timeout (the SDK's per-attempt Timeout bounds each attempt) and
        // pooled connections recycled so a long-lived singleton still follows DNS changes.
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.TryAddSingleton<KeyedTurns>();
        services.TryAddSingleton<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    internal static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = settings.IsEuRegion ? ServerEnvironment.Eu : ServerEnvironment.Us,
            // Always set in code, so the SDK's MAXIO_ADVANCED_BILLING_BASIC_AUTH_* environment fallback is never consulted.
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" },
            Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
            Logging = new LoggingOptions
            {
                // Explicit factory: disables the MAXIO_ADVANCED_BILLING_LOG variable, which could otherwise turn on
                // verbatim body logging (customer e-mail/names) without a deploy.
                LoggerFactory = loggerFactory,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        // Every operation in scope resolves through the Production server group. Configure both regions so whichever
        // Environment is selected uses the same site / override.
        var subdomain = settings.Subdomain?.Trim() ?? string.Empty;
        options.Server.Production.Us.Site = subdomain;
        options.Server.Production.Eu.Site = subdomain;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            var baseUrl = settings.BaseUrl.Trim();
            options.Server.Production.Us.BaseUrl = baseUrl;
            options.Server.Production.Eu.BaseUrl = baseUrl;
        }

        return options;
    }
}
