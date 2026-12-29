using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Name of the HttpClient the Maxio SDK client uses (tests chain a stub handler onto it).</summary>
    public const string HttpClientName = "Maxio";

    /// <summary>Per-attempt SDK timeout. The whole-call budget is enforced by <see cref="SubscriptionService"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(8);

    public static IHttpClientBuilder AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: the host refuses to start when a required key is missing/blank.
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => MaxioSettings.Validate(s).Count == 0,
                "Invalid Maxio configuration. Set Maxio:ApiKey, Maxio:Subdomain, Maxio:ProductFamilyHandle (via user-secrets or the host's configuration provider); Maxio:BaseUrl is optional.")
            .ValidateOnStart();

        var builder = services.AddHttpClient(HttpClientName)
            .ConfigureHttpClient(c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Options are built once, when the client is first resolved; a rotated key needs a restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = AttemptTimeout,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false, // request bodies carry shopper PII
                },
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddScoped<IShopperDirectory, IdentityShopperDirectory>();
        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return builder;
    }
}
