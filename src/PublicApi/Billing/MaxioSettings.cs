using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    public static void Register(IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
                uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0)
                throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS base address (HTTP allowed on loopback).");
        }
        else if (Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns || settings.Subdomain.Contains('.'))
            throw new InvalidOperationException("Maxio:Subdomain must be a site name when Maxio:BaseUrl is not set.");

        services.AddSingleton(settings);
        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingService>();
        services.AddHostedService<BillingReconciliation>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Environment = ServerEnvironment.Us;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new() { MaxRetries = 1 };
            options.Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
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
