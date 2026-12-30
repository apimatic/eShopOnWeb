using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>The password half of Maxio's Basic auth; the API key is the username (documented by Maxio).</summary>
    private const string MaxioBasicAuthPassword = "x";

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings are bound from the
    /// <c>Maxio:</c> section and validated when the host starts — a missing key refuses to boot.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // Our own singleton registration wins over the SDK extension's TryAddSingleton, so the client is built
        // from the validated settings. It is built once, on first resolve: a rotated API key takes effect on restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildClientOptions(settings,
                sp.GetRequiredService<ILoggerFactory>(), sp.GetService<TimeProvider>() ?? TimeProvider.System));
        });

        // Registers the SDK's named HttpClient (infinite HttpClient.Timeout — options.Timeout bounds each attempt).
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a long-lived singleton: recycle pooled connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<SiteCollectionMethodCache>();
        services.AddScoped<IShopperDirectory, IdentityShopperDirectory>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();
        return services;
    }

    public static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, ILoggerFactory loggerFactory, TimeProvider timeProvider)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = MaxioBasicAuthPassword,
            },
            Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
            TimeProvider = timeProvider,
        };

        // Assigning the factory explicitly also disables the SDK's MAXIO_ADVANCED_BILLING_LOG variable.
        // Request bodies (which carry shopper email/name) are never logged: LogRequestBody stays false.
        options.Logging = options.Logging with { LoggerFactory = loggerFactory, LogRequestBody = false };

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain.Trim();
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Used verbatim as the base address instead of the subdomain-derived one.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
        }

        return options;
    }
}
