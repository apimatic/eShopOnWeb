using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>PayPal:</c> section, validates it eagerly (the host refuses to start on a missing or blank
    /// credential), and registers the PayPal client — built once, so a rotated secret needs a restart — and the payment services.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new PayPalSettings();
        configuration.GetSection(PayPalSettings.SectionName).Bind(settings);
        settings.Validate();
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!.Trim(), ClientSecret = settings.ClientSecret!.Trim() };
            options.Environment = ServerEnvironment.Sandbox;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim for every call; the OAuth token request resolves through the same server options.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            }
            options.Timeout = settings.AttemptTimeout;
            // Request bodies carry card data: body and header logging stay off (the DI container supplies the logger factory).
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    /// <summary>
    /// Lets the documented variable names fill any <c>PayPal:</c> key that no other source set.
    /// Inserted first, so appsettings, user-secrets and <c>PayPal__*</c> variables all win over it.
    /// </summary>
    public static IConfigurationBuilder AddPayPalEnvironmentFallback(this IConfigurationBuilder builder)
    {
        var map = new (string Key, string Variable)[]
        {
            ("PayPal:ClientId", "PAYPAL_CLIENT_ID"), ("PayPal:ClientSecret", "PAYPAL_CLIENT_SECRET"),
            ("PayPal:Environment", "PAYPAL_ENVIRONMENT"), ("PayPal:Currency", "PAYPAL_CURRENCY"),
        };
        var values = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var (key, variable) in map)
        {
            var v = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(v)) values[key] = v;
        }
        // Inserted at index 0 so every other source (appsettings, user-secrets, PayPal__* variables) overrides it.
        builder.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = values });
        return builder;
    }
}
