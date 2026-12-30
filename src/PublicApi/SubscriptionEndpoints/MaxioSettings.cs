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

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = Environment.GetEnvironmentVariable("MAXIO_API_KEY") ?? "";
    public string Subdomain { get; init; } = Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN") ?? "";
    public string ProductFamilyHandle { get; init; } = Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY") ?? "";
    public string? BaseUrl { get; init; }

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");

        if (string.IsNullOrEmpty(settings.BaseUrl))
        {
            if (!Regex.IsMatch(settings.Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"))
                throw new InvalidOperationException("A valid Maxio:Subdomain is required without Maxio:BaseUrl.");
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url) ||
                 url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0 ||
                 url.Query.Length > 0 || url.Fragment.Length > 0)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS base address.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            if (string.IsNullOrEmpty(settings.BaseUrl))
                options.Server.Production.Us.Site = settings.Subdomain;
            else
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;

            options.Timeout = TimeSpan.FromSeconds(6);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
    }
}
