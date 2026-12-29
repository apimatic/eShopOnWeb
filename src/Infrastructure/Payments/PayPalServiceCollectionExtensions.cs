using System;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers PayPal payments. Settings come from the <c>PayPal:</c> section
    /// (ClientId, ClientSecret, Environment, Currency, BaseUrl); the host refuses to start when they are invalid.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .PostConfigure(s =>
            {
                // Deployments that only export the PAYPAL_* variables still work; the PayPal: keys win when set.
                s.ClientId = Pick(s.ClientId, configuration["PAYPAL_CLIENT_ID"]);
                s.ClientSecret = Pick(s.ClientSecret, configuration["PAYPAL_CLIENT_SECRET"]);
                s.Environment = Pick(s.Environment, configuration["PAYPAL_ENVIRONMENT"]);
                s.Currency = Pick(s.Currency, configuration["PAYPAL_CURRENCY"]);
            })
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>());

        // One long-lived client: it owns the OAuth token cache. Options are captured once, when first resolved,
        // so a rotated secret takes effect on restart.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<PayPalSettings>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Timeout = TimeSpan.FromSeconds(20), // per attempt; the whole call is bounded in PayPalApi
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!.Trim(), ClientSecret = settings.ClientSecret!.Trim() },
                Logging = new LoggingOptions
                {
                    // Card numbers travel in JSON bodies: never log bodies, and an explicit factory keeps
                    // PAY_PAL_SERVER_SDK_LOG from switching body logging on.
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            // The SDK declares only a sandbox environment. A BaseUrl override is used verbatim for every call,
            // the OAuth token request included.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();

            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            return new PayPalServerSdkClient(http, options);
        });
        services.AddSingleton<PayPalApi>();
        services.AddSingleton<PaymentLocks>();
        services.AddScoped<IPaymentService, PaymentService>();
        return services;
    }

    private static string? Pick(string? configured, string? fallback) => string.IsNullOrWhiteSpace(configured) ? fallback : configured;
}
