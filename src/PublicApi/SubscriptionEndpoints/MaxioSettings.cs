using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public bool HasValidAddress()
    {
        if (string.IsNullOrWhiteSpace(BaseUrl))
            return !string.IsNullOrWhiteSpace(Subdomain) && !Subdomain.Contains('.')
                && Uri.CheckHostName(Subdomain) == UriHostNameType.Dns;

        return Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0;
    }
}

internal static class BillingRegistration
{
    internal const string ClientName = "SubscriptionBilling";

    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration config)
    {
        services.AddScoped<BillingWrites>();
        services.AddScoped<SubscriptionService>();

        services.AddOptions<MaxioSettings>()
            .Bind(config.GetSection("Maxio"))
            .Configure(settings =>
            {
                settings.ApiKey ??= config["MAXIO_API_KEY"];
                settings.Subdomain ??= config["MAXIO_SITE_SUBDOMAIN"];
                settings.ProductFamilyHandle ??= config["MAXIO_DEFAULT_PRODUCT_FAMILY"];
            })
            .Validate(x => !string.IsNullOrWhiteSpace(x.ApiKey), "Maxio:ApiKey is required.")
            .Validate(x => !string.IsNullOrWhiteSpace(x.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(x => x.HasValidAddress(), "Configure Maxio:Subdomain or a valid Maxio:BaseUrl.")
            .ValidateOnStart();

        services.AddHttpClient(ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan);

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(8),
                Retry = new() { MaxRetries = 1 },
                Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.Site = settings.Subdomain!;
            else
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(ClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });
    }
}
