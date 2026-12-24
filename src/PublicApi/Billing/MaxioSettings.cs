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

public sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection("Maxio"))
            .PostConfigure(o =>
            {
                o.ApiKey ??= configuration["MAXIO_API_KEY"];
                o.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
                o.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            })
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.CheckHostName(o.Subdomain) == UriHostNameType.Dns
                && !o.Subdomain!.Contains('.'), "Maxio:Subdomain is required without Maxio:BaseUrl.")
            .Validate(o => string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback)
                && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "", "Invalid Maxio:BaseUrl.")
            .ValidateOnStart();

        services.AddHttpClient(nameof(MaxioAdvancedBillingClient), c => c.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(8),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(MaxioAdvancedBillingClient));
            return new MaxioAdvancedBillingClient(http, options);
        });
    }
}
