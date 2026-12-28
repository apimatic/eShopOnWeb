using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Lets the plain PAYPAL_* variables feed the PayPal: keys when those keys are not set by any other source
    /// (user-secrets, appsettings, PayPal__* variables). Values are read at runtime only, never written anywhere.
    /// </summary>
    public static IConfigurationBuilder AddPayPalEnvironmentFallback(this IConfigurationBuilder builder)
    {
        var config = builder.Build();
        var map = new Dictionary<string, string?>();
        void Map(string key, string variable)
        {
            if (string.IsNullOrWhiteSpace(config[$"{PayPalSettings.SectionName}:{key}"]) && Environment.GetEnvironmentVariable(variable) is { Length: > 0 } v)
                map[$"{PayPalSettings.SectionName}:{key}"] = v;
        }
        Map("ClientId", "PAYPAL_CLIENT_ID");
        Map("ClientSecret", "PAYPAL_CLIENT_SECRET");
        Map("Environment", "PAYPAL_ENVIRONMENT");
        Map("Currency", "PAYPAL_CURRENCY");
        Map("BaseUrl", "PAYPAL_BASE_URL");
        return map.Count == 0 ? builder : builder.AddInMemoryCollection(map);
    }

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, PayPalSettings settings)
    {
        services.AddSingleton(settings);

        // One long-lived SDK client: it owns the OAuth token cache. Options are read once, when it is first resolved,
        // so a rotated secret takes effect on restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the gateway bounds each whole call
            // Request bodies carry card numbers: never log them (LogRequestBody stays false; the DI-supplied
            // LoggerFactory also disarms the SDK's PAY_PAL_SERVER_SDK_LOG variable).
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl; // verbatim base for every call, token request included
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedLocks>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
