using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal record BillingSite(string Key, string Family);

public static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Maxio");
        var key = section["ApiKey"] ?? configuration["MAXIO_API_KEY"];
        var family = section["ProductFamilyHandle"] ?? configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"];
        var subdomain = section["Subdomain"] ?? configuration["MAXIO_SITE_SUBDOMAIN"];
        var baseUrl = section["BaseUrl"];
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(family)) throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (baseUrl == null)
        {
            if (subdomain == null || !Regex.IsMatch(subdomain, @"\A[a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\z"))
                throw new InvalidOperationException("Maxio:Subdomain must be a valid site label.");
        }
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || baseUrl != baseUrl.Trim() ||
                 uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" ||
                 (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl must be a trusted HTTPS address or a loopback test address.");

        services.AddSingleton(new BillingSite(BillingClaim.Key(baseUrl ?? subdomain!.ToLowerInvariant()), family));
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = key, Password = "x" };
            if (baseUrl != null) options.Server.Production.Us.BaseUrl = baseUrl;
            else options.Server.Production.Us.Site = subdomain!;
            options.Timeout = TimeSpan.FromSeconds(4);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                RedactedKeys = [.. options.Logging.RedactedKeys, "first_name", "last_name", "email", "reference", "customer_id"]
            };
        }).RemoveAllLoggers().ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<ApplicationCore.Interfaces.ISubscriptionService, SubscriptionService>();
        services.AddScoped<IBillingReconciliation, SubscriptionService>();
    }
}
