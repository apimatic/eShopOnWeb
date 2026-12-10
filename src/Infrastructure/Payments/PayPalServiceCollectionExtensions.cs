using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PayPal gateway, the SDK client and the payment claim store. Settings are bound from the
    /// <c>PayPal:</c> section; call <see cref="EnsurePayPalConfigured"/> at startup so a missing credential stops the
    /// host instead of surfacing on the first payment.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSettings.SectionName);
        services.Configure<PayPalSettings>(section);

        services.AddPayPalServerSdkClient(options =>
            {
                // Runs once, when the singleton client is first resolved: a rotated secret takes effect after a restart.
                var settings = section.Get<PayPalSettings>() ?? new PayPalSettings();
                var errors = settings.Validate();
                if (errors.Count > 0)
                {
                    throw new InvalidOperationException(string.Join(" ", errors));
                }

                // Set in code so the SDK's own PAY_PAL_SERVER_SDK_OAUTH2_* environment fallback is never the source.
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId!,
                    ClientSecret = settings.ClientSecret!,
                };
                options.Environment = ServerEnvironment.Sandbox;
                if (settings.HasBaseUrlOverride)
                {
                    // Used verbatim for every call, including the OAuth token request (resolved through the same server).
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;
                }
                options.Timeout = settings.RequestTimeout; // per attempt; the gateway bounds the whole call
                options.Logging = new LoggingOptions
                {
                    // Card numbers and security codes travel in JSON request bodies: never log bodies or headers.
                    // LoggerFactory is filled from the host's ILoggerFactory by AddPayPalServerSdkClient, which also
                    // disarms the PAY_PAL_SERVER_SDK_LOG environment switch.
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton over one HttpClient: recycle connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<IPaymentGateway, PayPalPaymentGateway>();
        services.AddScoped<IPaymentClaimStore, PaymentClaimStore>();
        return services;
    }

    /// <summary>Fails fast (before the host serves requests) when a PayPal setting is missing or invalid.</summary>
    public static void EnsurePayPalConfigured(this IServiceProvider services)
    {
        var settings = services.GetRequiredService<IOptions<PayPalSettings>>().Value;
        var errors = settings.Validate();
        if (errors.Count > 0)
        {
            throw new InvalidOperationException("PayPal is not configured: " + string.Join(" ", errors) +
                " Set the values with 'dotnet user-secrets' (development) or environment variables such as PayPal__ClientId.");
        }
        // Build the SDK client now so a configuration error surfaces at startup, not on the first payment.
        services.GetRequiredService<PayPalServerSdkClient>();
    }
}
