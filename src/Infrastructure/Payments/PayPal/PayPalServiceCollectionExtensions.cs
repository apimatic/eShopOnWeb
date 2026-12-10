using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Maps the deployment's <c>PAYPAL_CLIENT_ID</c>, <c>PAYPAL_CLIENT_SECRET</c>, <c>PAYPAL_ENVIRONMENT</c>,
    /// <c>PAYPAL_CURRENCY</c> and <c>PAYPAL_BASE_URL</c> environment variables onto the <c>PayPal:</c> keys, when they are
    /// set. Values set this way take precedence over files and user-secrets.
    /// </summary>
    public static IConfigurationBuilder AddPayPalEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        var mapped = new Dictionary<string, string?>();
        void Map(string variable, string key)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) mapped[$"{PayPalSettings.SectionName}:{key}"] = value;
        }

        Map("PAYPAL_CLIENT_ID", nameof(PayPalSettings.ClientId));
        Map("PAYPAL_CLIENT_SECRET", nameof(PayPalSettings.ClientSecret));
        Map("PAYPAL_ENVIRONMENT", nameof(PayPalSettings.Environment));
        Map("PAYPAL_CURRENCY", nameof(PayPalSettings.Currency));
        Map("PAYPAL_BASE_URL", nameof(PayPalSettings.BaseUrl));
        return configuration.AddInMemoryCollection(mapped);
    }

    /// <summary>
    /// Registers the PayPal SDK client and <see cref="IPaymentGateway"/>. Throws — so the host refuses to start — when
    /// any required <c>PayPal:</c> setting is missing or invalid.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.EnsureValid();
        services.AddSingleton(settings);

        // The options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                var baseUrl = settings.EffectiveBaseUrl;
                if (baseUrl is not null)
                {
                    // Every PayPal call resolves through the Default server group — the OAuth token request included.
                    options.Server.Default.Sandbox.BaseUrl = baseUrl;
                }

                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId!.Trim(),
                    ClientSecret = settings.ClientSecret!.Trim(),
                };
                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
                // POSTs keep the default: never resent by the SDK on a 500/connection failure; the gateway owns replays.
                options.Retry = new RetryOptions();
                // Card numbers travel in JSON request bodies: body and header logging stay off. The DI extension
                // fills LoggerFactory from the host, which also disables the SDK's PAY_PAL_SERVER_SDK_LOG switch.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton; recycle pooled connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<IPaymentGateway, PayPalPaymentGateway>();
        return services;
    }
}
