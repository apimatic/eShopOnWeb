using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class BillingRegistration
{
    public static bool AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<SubscriptionBilling>();
        var section = configuration.GetSection("Maxio");
        if (!section.Exists()) return false;

        var settings = section.Get<MaxioSettings>()!;
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) throw Missing("ApiKey");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle)) throw Missing("ProductFamilyHandle");
        if (settings.BaseUrl is null && (string.IsNullOrWhiteSpace(settings.Subdomain) ||
            !Regex.IsMatch(settings.Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z")))
            throw Missing("Subdomain");
        if (settings.BaseUrl is not null && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            settings.BaseUrl.Contains('{') || settings.BaseUrl.Contains('}') || settings.BaseUrl != settings.BaseUrl.Trim()))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL (HTTP is allowed only on loopback) without credentials, query or fragment.");

        services.AddSingleton(settings);
        services.AddSingleton<MaxioGateway>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            if (settings.BaseUrl is not null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else options.Server.Production.Us.Site = settings.Subdomain!;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Retry = RetryOptions.Disabled();
            options.Timeout = TimeSpan.FromSeconds(3);
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }).RemoveAllLoggers();
        return true;
    }

    private static InvalidOperationException Missing(string key) =>
        new($"Maxio:{key} must be configured before enabling subscription billing.");
}
