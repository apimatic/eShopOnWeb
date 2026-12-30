using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public static class BillingConfiguration
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // The supplied environment names are aliases for the corresponding Maxio section keys.
        foreach (var item in new[] { ("MAXIO_API_KEY", "Maxio:ApiKey"), ("MAXIO_SITE_SUBDOMAIN", "Maxio:Subdomain"), ("MAXIO_DEFAULT_PRODUCT_FAMILY", "Maxio:ProductFamilyHandle") })
        {
            var value = Environment.GetEnvironmentVariable(item.Item1);
            // Explicit section environment variables retain normal configuration precedence.
            if (!string.IsNullOrWhiteSpace(value) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(item.Item2.Replace(":", "__"))))
                configuration[item.Item2] = value;
        }
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new MaxioSettings();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) throw new InvalidOperationException("Maxio:Subdomain is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)) throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (!string.IsNullOrEmpty(settings.BaseUrl) && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != "https" && uri.Scheme != "http")))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrEmpty(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddScoped<SubscriptionBillingService>();
        return services;
    }
}
