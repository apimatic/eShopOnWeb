using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = null!;
    public string Subdomain { get; set; } = null!;
    public string ProductFamilyHandle { get; set; } = null!;
    public string? BaseUrl { get; set; }

    public bool HasOverride => !string.IsNullOrWhiteSpace(BaseUrl);
}

internal static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .PostConfigure(settings =>
            {
                settings.ApiKey ??= configuration["MAXIO_API_KEY"]!;
                settings.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"]!;
                settings.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"]!;
            })
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => s.HasOverride || !string.IsNullOrWhiteSpace(s.Subdomain)
                && Uri.CheckHostName(s.Subdomain) == UriHostNameType.Dns && !s.Subdomain.Contains('.'),
                "Maxio:Subdomain must be a single DNS label.")
            .Validate(s => !s.HasOverride || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var url)
                && url.Scheme is "https" or "http" && url.UserInfo.Length == 0
                && url.Query.Length == 0 && url.Fragment.Length == 0, "Maxio:BaseUrl must be an HTTP(S) base address.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                UseCookies = false
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(6),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (settings.HasOverride)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddScoped<MaxioBilling>();
        services.AddScoped<BillingWrites>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        services.AddHostedService<BillingRecoveryService>();
    }
}
