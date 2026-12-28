using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    private const string HTTP_CLIENT_NAME = "MaxioBilling";

    /// <summary>
    /// Registers the Maxio client and the subscription service. Settings come from the "Maxio" section
    /// (Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle, Maxio:BaseUrl) and are validated at host start.
    /// The client is built once, on first resolve: a rotated API key needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured (set it via user-secrets or environment).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured (set it via user-secrets or environment).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured (set it via user-secrets or environment).")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddHttpClient(HTTP_CLIENT_NAME, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(10), // per attempt; the whole call is bounded by the service
                Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false // bodies carry customer name/email
                }
            };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim(); // verbatim override

            var http = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>().CreateClient(HTTP_CLIENT_NAME);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddSingleton<ISubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
