using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for the SDK (writes pass their own per-call value).</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers settings (validated on host start, so a missing credential stops the host),
    /// ONE long-lived Maxio client, and the subscription service.
    /// The client captures its options when first resolved: a rotated key needs a process restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .Validate(s => MaxioSettings.IsValid(s), "Maxio configuration is invalid; see the Maxio: section keys ApiKey, Subdomain, ProductFamilyHandle, BaseUrl.")
            .ValidateOnStart();

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildOptions(settings, sp.GetRequiredService<ILoggerFactory>()));
        });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    public static MaxioAdvancedBillingClientOptions BuildOptions(MaxioSettings settings, ILoggerFactory? loggerFactory)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
            Timeout = AttemptTimeout,
            Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 },
            // Explicit factory: request bodies (customer personal data) are never logged and the SDK's
            // MAXIO_ADVANCED_BILLING_LOG variable cannot arm body logging.
            Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions
            {
                LoggerFactory = loggerFactory ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                LogRequestBody = false,
            },
        };
        options.Server.Production.Us.Site = settings.Subdomain!;
        options.Server.Production.Eu.Site = settings.Subdomain!;
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // Used verbatim, whichever region is selected.
            options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
        }
        return options;
    }
}
