using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record MaxioSettings(string ApiKey, string Subdomain, string ProductFamilyHandle, string? BaseUrl);

public static class MaxioRegistration
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration config)
    {
        string Required(string key) => !string.IsNullOrWhiteSpace(config[key]) ? config[key]! :
            throw new InvalidOperationException($"Missing required configuration: {key}");
        var settings = new MaxioSettings(Required("Maxio:ApiKey"), Required("Maxio:Subdomain"),
            Required("Maxio:ProductFamilyHandle"), config["Maxio:BaseUrl"]);
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttps && url.Scheme != Uri.UriSchemeHttp)))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) URL.");
        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrEmpty(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.Timeout = TimeSpan.FromSeconds(15);
            options.Retry = RetryOptions.Disabled();
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
