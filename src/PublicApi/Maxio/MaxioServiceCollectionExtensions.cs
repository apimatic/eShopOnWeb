using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole-call budget is enforced in <see cref="SubscriptionService"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services)
    {
        services.AddOptions<MaxioSettings>()
            .BindConfiguration(MaxioSettings.SectionName)
            .Validate(s => s.MissingKeys().Count == 0,
                "Maxio configuration is incomplete: Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle must all be set " +
                "(user-secrets or environment).")
            .ValidateOnStart();

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Built once at first resolution: a rotated key takes effect on process restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = AttemptTimeout,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            // Request bodies carry customer name/email: never log them, and pin the factory so
            // MAXIO_ADVANCED_BILLING_LOG cannot switch body logging on.
            options.Logging = options.Logging with
            {
                LogRequestBody = false,
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
            };
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<MaxioGate>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
