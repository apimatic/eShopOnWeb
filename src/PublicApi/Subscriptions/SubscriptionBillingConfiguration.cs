using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public static class SubscriptionBillingConfiguration
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) throw new InvalidOperationException("Maxio:Subdomain is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)) throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (!string.IsNullOrEmpty(settings.BaseUrl) && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");

        services.AddSingleton(settings);
        services.AddSingleton(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(5),
                Retry = new RetryOptions { MaxRetries = 1 },
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false }
            };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrEmpty(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            return new MaxioAdvancedBillingClient(new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan }, options);
        });
        services.AddScoped<SubscriptionBillingService>();
        return services;
    }
}
