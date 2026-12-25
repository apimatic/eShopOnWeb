using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record MaxioSettings(string ApiKey, string Subdomain, string ProductFamilyHandle, string? BaseUrl);

public static class MaxioRegistration
{
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        static string Required(string? value, string key) =>
            !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"{key} must be configured.");

        var settings = new MaxioSettings(
            Required(configuration["Maxio:ApiKey"] ?? configuration["MAXIO_API_KEY"], "Maxio:ApiKey"),
            Required(configuration["Maxio:Subdomain"] ?? configuration["MAXIO_SITE_SUBDOMAIN"], "Maxio:Subdomain"),
            Required(configuration["Maxio:ProductFamilyHandle"] ?? configuration["MAXIO_DEFAULT_PRODUCT_FAMILY"], "Maxio:ProductFamilyHandle"),
            configuration["Maxio:BaseUrl"]);
        if (settings.Subdomain.Length > 63 || !System.Text.RegularExpressions.Regex.IsMatch(settings.Subdomain, "^[a-zA-Z0-9]+(?:-[a-zA-Z0-9]+)*$"))
            throw new InvalidOperationException("Maxio:Subdomain is invalid.");
        if (!string.IsNullOrEmpty(settings.BaseUrl) &&
            (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttps && !(uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp))))
            throw new InvalidOperationException("Maxio:BaseUrl must be an HTTPS URL (HTTP is allowed only on loopback).");

        services.AddSingleton(settings);
        services.AddTransient<SingleSendGuard>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrEmpty(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = RetryOptions.Disabled();
            // Names, emails, and reference-bearing paths must not enter SDK logs.
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }).AddHttpMessageHandler<SingleSendGuard>();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<SubscriptionService>();
        services.AddHostedService<SubscriptionReconciler>();
        return services;
    }
}
