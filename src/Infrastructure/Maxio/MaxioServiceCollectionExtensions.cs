using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout; the whole-call budget is enforced in <see cref="MaxioSubscriptionService"/>.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // The client (and its options) is built once, on first resolution: a rotated key needs a restart.
        services.AddHttpClient(ServiceCollectionExtensions.HttpClientName)
            .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton<MaxioAdvancedBillingClient>(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Timeout = AttemptTimeout,
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            options.Server.Production.Us.Site = s.Subdomain!;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Production.Us.BaseUrl = s.BaseUrl!;
            // LoggerFactory is set explicitly; request bodies (customer PII) are never logged.
            options.Logging = options.Logging with
            {
                LogRequestBody = false,
                LoggerFactory = sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>()
            };
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
