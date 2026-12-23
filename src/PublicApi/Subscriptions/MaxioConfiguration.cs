using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    public string Site => string.IsNullOrEmpty(BaseUrl) ? Subdomain : BaseUrl;
    public string SiteKey => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Site)));
}

internal static class MaxioConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration config)
    {
        var section = config.GetSection("Maxio");
        services.AddOptions<MaxioSettings>()
            .Configure(o =>
            {
                o.ApiKey = config["MAXIO_API_KEY"] ?? "";
                o.Subdomain = config["MAXIO_SITE_SUBDOMAIN"] ?? "";
                o.ProductFamilyHandle = config["MAXIO_DEFAULT_PRODUCT_FAMILY"] ?? "";
            })
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(o => !string.IsNullOrEmpty(o.BaseUrl) ||
                (!o.Subdomain.Contains('.') && Uri.CheckHostName(o.Subdomain) == UriHostNameType.Dns),
                "Maxio:Subdomain must be a site name.")
            .Validate(o => string.IsNullOrEmpty(o.BaseUrl) ||
                (Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var url) &&
                 (url.Scheme == Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttp) &&
                 url.UserInfo == "" && url.Query == "" && url.Fragment == ""),
                "Maxio:BaseUrl must be an absolute HTTP(S) base address.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), http => http.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            })
            .RemoveAllLoggers();

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false },
                Timeout = TimeSpan.FromSeconds(8),
                Retry = RetryOptions.Disabled()
            };
            if (!string.IsNullOrEmpty(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            else if (string.Equals(config["MAXIO_ENVIRONMENT"], nameof(ServerEnvironment.Eu), StringComparison.OrdinalIgnoreCase))
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = settings.Subdomain;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain;
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddHostedService<BillingReconciliation>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<MaxioBilling>();
        services.AddScoped<SubscriptionService>();
    }
}
