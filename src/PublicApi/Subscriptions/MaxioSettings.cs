using System;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }

    internal string SiteKey => Hash(BaseUrl ?? Subdomain.ToLowerInvariant());
    internal static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Maxio");
        var settings = new MaxioSettings
        {
            ApiKey = configuration["MAXIO_API_KEY"] ?? "",
            Subdomain = configuration["MAXIO_SITE_SUBDOMAIN"] ?? "",
            ProductFamilyHandle = configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"] ?? ""
        };
        section.Bind(settings);
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            settings.BaseUrl = null;
            if (!Regex.IsMatch(settings.Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"))
                throw new InvalidOperationException("A valid Maxio:Subdomain is required.");
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                 !(uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
                 uri.UserInfo != "" || uri.Fragment != "" || uri.Query != "")
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL (HTTP allowed on loopback).");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Retry = RetryOptions.Disabled();
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
    }
}
