using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Maxio HTTP call (the SDK default of 100 s is far too long for a request path).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Connections are recycled on this timer so the singleton client still follows DNS changes.</summary>
    private static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Adds the <c>MAXIO_*</c> environment variables as a low-priority fallback for the <c>Maxio:</c> keys.
    /// Any value already configured (user-secrets, appsettings, <c>Maxio__*</c>) wins.
    /// </summary>
    public static IConfigurationBuilder AddMaxioEnvironmentFallbacks(this IConfigurationManager configuration)
    {
        var fallbacks = MaxioSettings.EnvironmentFallbacks(
            key => configuration[key],
            Environment.GetEnvironmentVariable).ToList();
        return fallbacks.Count == 0 ? configuration : configuration.AddInMemoryCollection(fallbacks);
    }

    /// <summary>
    /// Registers the Maxio Advanced Billing SDK client (singleton, validated settings, fail-fast at startup)
    /// and the subscription billing service that fronts it.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            // options.Timeout is the per-attempt bound; the HttpClient's own timeout must not race it.
            .ConfigureHttpClient(static httpClient => httpClient.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                PooledConnectionLifetime = PooledConnectionLifetime,
            });

        // Registered by hand (instead of AddMaxioAdvancedBillingClient) so the options are built from the
        // validated IOptions<MaxioSettings> resolved from the container. The options are built once, when the
        // singleton is first resolved: a rotated API key takes effect after a process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            var options = BuildClientOptions(
                settings,
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetService<TimeProvider>() ?? TimeProvider.System);
            return new MaxioAdvancedBilling.MaxioAdvancedBillingClient(httpClient, options);
        });

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }

    public static MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions BuildClientOptions(
        MaxioSettings settings, ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        var options = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions
        {
            // "The username is a Maxio Chargify API key. The password is x."
            BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials
            {
                Username = settings.ApiKey.Trim(),
                Password = "x",
            },
            Environment = MaxioAdvancedBilling.Servers.ServerEnvironment.Us,
            Timeout = AttemptTimeout,
            TimeProvider = timeProvider,
        };

        // Customer creation carries name + e-mail: bodies and headers are never logged. Assigning the
        // LoggerFactory explicitly also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG environment switch.
        options.Logging = options.Logging with
        {
            LoggerFactory = loggerFactory,
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };

        // Environment is captured at construction, so the server override goes on the Us options that are read.
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }
        else
        {
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
        }

        return options;
    }
}
