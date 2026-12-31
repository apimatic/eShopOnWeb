using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string ProductFamilyHandle { get; set; } = null!;
    public string? BaseUrl { get; set; }
}

internal static class BillingConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new BillingSettings();
        configuration.GetSection("Maxio").Bind(settings);
        settings.ApiKey ??= configuration["MAXIO_API_KEY"];
        settings.Subdomain ??= configuration["MAXIO_SITE_SUBDOMAIN"];
        settings.ProductFamilyHandle ??= configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"]!;

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Regex.IsMatch(settings.Subdomain ?? "", @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"))
                throw new InvalidOperationException("Maxio:Subdomain must be a valid site label.");
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url) ||
                 (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp) ||
                 url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) base address.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;

            options.Timeout = TimeSpan.FromSeconds(6);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false
        });

        services.AddScoped<BillingClaims>();
        services.AddScoped<SubscriptionService>();
    }
}
