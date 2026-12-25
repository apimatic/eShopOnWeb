using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }
}

public static class MaxioConfiguration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        // Capture a single configuration snapshot for both SDK requests and the claim partition.
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (!Regex.IsMatch(settings.Subdomain, @"\A[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
            throw new InvalidOperationException("Maxio:Subdomain must be a valid site label.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (settings.BaseUrl is not null &&
            (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url) ||
             !(url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback)) ||
             url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS base address or local test URL.");

        services.AddSingleton(settings);
        services.AddScoped<MaxioGateway>();
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddHostedService<BillingRecovery>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new() { MaxRetries = 1 };
            options.Logging = new()
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false
            };
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
    }
}
