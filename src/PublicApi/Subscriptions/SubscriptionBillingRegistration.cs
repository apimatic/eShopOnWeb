using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionBillingRegistration
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        // The host refuses to start when a setting is missing, instead of failing on the first request.
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain) || !string.IsNullOrWhiteSpace(s.BaseUrl),
                "Maxio:Subdomain is not configured (it is required unless Maxio:BaseUrl is set).")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || IsHttpUrl(s.BaseUrl),
                "Maxio:BaseUrl must be an absolute http or https URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options => Configure(options, section.Get<MaxioSettings>() ?? new MaxioSettings()))
            // The client is a singleton, so recycle pooled connections to pick up DNS changes.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            // The SDK logs its own requests with query values masked; HttpClient's logger would not mask them.
            .RemoveAllLoggers();

        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<ISubscriptionClaimStore, SubscriptionClaimStore>();
        services.AddScoped<MaxioGateway>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();
        services.AddScoped<ShopperResolver>();

        return services;
    }

    private static void Configure(MaxioAdvancedBillingClientOptions options, MaxioSettings settings)
    {
        // Maxio takes the API key as the Basic username and the literal "x" as the password.
        options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
        options.Environment = ServerEnvironment.Us;

        if (!string.IsNullOrWhiteSpace(settings.Subdomain))
        {
            options.Server.Production.Us.Site = settings.Subdomain;
        }

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = settings.BaseUrl;
        }

        options.Timeout = AttemptTimeout;
        options.Retry = new RetryOptions { MaxRetries = 2 };
    }

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
