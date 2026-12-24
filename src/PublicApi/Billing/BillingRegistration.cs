using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }
}

internal static class BillingRegistration
{
    public static void AddBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Set Maxio:ApiKey.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Set Maxio:ProductFamilyHandle.");
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(settings.Subdomain) || settings.Subdomain.Contains('.') ||
                Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns)
                throw new InvalidOperationException("Set Maxio:Subdomain to a valid site name.");
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url) ||
                 (url.Scheme != Uri.UriSchemeHttps && !(url.IsLoopback && url.Scheme == Uri.UriSchemeHttp)) ||
                 url.UserInfo.Length + url.Query.Length + url.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Set Maxio:BaseUrl to an HTTPS base address (HTTP allowed on loopback).");
        }

        services.AddSingleton(settings);
        services.AddScoped<MaxioGateway>();
        services.AddScoped<SubscriptionService>();
        services.AddHostedService<BillingReconciler>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain!;

            options.Timeout = TimeSpan.FromSeconds(5);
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
