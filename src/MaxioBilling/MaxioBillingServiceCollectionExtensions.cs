using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.MaxioBilling;

public static class MaxioBillingServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout for one Maxio HTTP request (the total per endpoint is enforced by the service).</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing, bound from the <c>Maxio</c>
    /// configuration section. The host refuses to start when a required <c>Maxio:*</c> key is missing.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        // The SDK client is a long-lived singleton over one named HttpClient (the SDK's own name, so tests can
        // swap its primary handler). Its handler is never rotated by the factory, so the pooled-connection
        // lifetime below is what keeps DNS fresh; the HttpClient's own timeout is infinite so that the SDK's
        // per-attempt Timeout is the only per-attempt bound.
        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(static httpClient => httpClient.Timeout = Timeout.InfiniteTimeSpan)
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton(sp =>
        {
            // Options are built once, when the client is first resolved: a rotated Maxio:ApiKey takes
            // effect after a restart.
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, BuildClientOptions(settings, sp));
        });

        services.AddSingleton<MaxioBillingGateway>();
        services.AddScoped<ClaimStore>();
        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }

    internal static MaxioAdvancedBillingClientOptions BuildClientOptions(MaxioSettings settings, IServiceProvider sp)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = settings.IsEuHosted ? ServerEnvironment.Eu : ServerEnvironment.Us,
            // Basic auth: the API key is the username, the password is the literal "x".
            BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" },
            Timeout = AttemptTimeout,
            // Reads may be retried; both writes in scope are additionally sent with MaxRetries = 0 per call.
            Retry = new RetryOptions { MaxRetries = 2 },
            TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            // Assigning the factory explicitly also disarms the SDK's MAXIO_ADVANCED_BILLING_LOG variable, and
            // request bodies (customer name and email) are never logged.
            Logging = new LoggingOptions
            {
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
            },
        };

        // Only the selected environment's server options are read, so configure that one.
        var site = settings.Subdomain?.Trim() ?? string.Empty;
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        if (settings.IsEuHosted)
        {
            options.Server.Production.Eu.Site = site;
            if (baseUrl is not null)
            {
                options.Server.Production.Eu.BaseUrl = baseUrl;
            }
        }
        else
        {
            options.Server.Production.Us.Site = site;
            if (baseUrl is not null)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
            }
        }

        return options;
    }
}
