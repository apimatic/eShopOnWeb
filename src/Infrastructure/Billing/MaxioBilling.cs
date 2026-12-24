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

public static class MaxioBilling
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<Settings>() ?? new();
        settings.Validate();
        services.AddSingleton(new BillingSite(BillingClaim.Digest(settings.BaseUrl ?? settings.Subdomain.ToLowerInvariant()),
            settings.ProductFamilyHandle));
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            if (settings.BaseUrl != null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            else
                options.Server.Production.Us.Site = settings.Subdomain;

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new() { MaxRetries = 1 };
            options.Logging = new() { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<SubscriptionService>();
        services.AddScoped<ISubscriptionService>(sp => sp.GetRequiredService<SubscriptionService>());
        services.AddScoped<MaxioGateway>();
        services.AddScoped<IBillingRecovery>(sp => sp.GetRequiredService<SubscriptionService>());
    }

    private sealed class Settings
    {
        public string ApiKey { get; init; } = "";
        public string Subdomain { get; init; } = "";
        public string ProductFamilyHandle { get; init; } = "";
        public string? BaseUrl { get; init; }

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException("Maxio:ApiKey is required.");
            if (string.IsNullOrWhiteSpace(ProductFamilyHandle)) throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
            if (BaseUrl == null)
            {
                if (!Regex.IsMatch(Subdomain, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?\z"))
                    throw new InvalidOperationException("Maxio:Subdomain must be a site label.");
            }
            else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
                (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
                uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS base URL (HTTP allowed on loopback).");
            }
        }
    }
}

internal record BillingSite(string Id, string Family);
