using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Models.Enums;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    private const string HttpClientName = "Maxio";

    /// <summary>
    /// Binds <c>Maxio:</c>, fails host startup when it is incomplete, and registers one long-lived SDK client.
    /// The options are captured when the client is first resolved, so a rotated key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .Validate(s => !string.IsNullOrWhiteSpace(s.BaseUrl) || !string.IsNullOrWhiteSpace(s.Subdomain),
                "Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).")
            .Validate(s => string.IsNullOrWhiteSpace(s.PaymentCollectionMethod)
                    || CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _),
                "Maxio:PaymentCollectionMethod is not a known collection method.")
            .Validate(s => s.CallBudgetSeconds > 0 && s.AttemptTimeoutSeconds > 0,
                "Maxio timeouts must be positive.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds),
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = s.BaseUrl; // verbatim override
            }
            else
            {
                options.Server.Production.Us.Site = s.Subdomain!;
            }
            // Explicit factory: MAXIO_ADVANCED_BILLING_LOG can never force request-body logging on.
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() };
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
