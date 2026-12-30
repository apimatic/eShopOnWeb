using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; init; }
}

internal static class BillingConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<BillingWrites>();
        services.AddScoped<SubscriptionActions>();
        services.AddScoped<SubscriptionService>();
        services.AddOptions<MaxioSettings>()
            // Deployments can provide the original sandbox variable names. Explicit
            // Maxio section values, including user-secrets, take precedence.
            .Configure(s =>
            {
                s.ApiKey = configuration["MAXIO_API_KEY"] ?? "";
                s.Subdomain = configuration["MAXIO_SITE_SUBDOMAIN"] ?? "";
                s.ProductFamilyHandle = configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"] ?? "";
            })
            .Bind(configuration.GetSection("Maxio"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.BaseUrl)
                ? Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri)
                    && uri.Scheme is "http" or "https" && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == ""
                : !string.IsNullOrWhiteSpace(s.Subdomain) && Uri.CheckHostName(s.Subdomain) == UriHostNameType.Dns
                    && !s.Subdomain.Contains('.'),
                "Supply Maxio:Subdomain or a valid Maxio:BaseUrl.")
            .ValidateOnStart();

        const string name = MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName;
        services.AddHttpClient(name, c => c.Timeout = Timeout.InfiniteTimeSpan)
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
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false },
                Timeout = TimeSpan.FromSeconds(8),
                Retry = new RetryOptions { MaxRetries = 1 }
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(name);
            return new MaxioAdvancedBillingClient(http, options);
        });
    }
}
