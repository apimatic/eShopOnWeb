using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalOptions>()
            .Bind(configuration.GetSection(PayPalOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientId), "PayPal:ClientId is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientSecret), "PayPal:ClientSecret is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Currency) && o.Currency!.Trim().Length == 3, "PayPal:Currency must be a 3-letter ISO currency code.")
            .Validate(o => o.IsSandbox || !string.IsNullOrWhiteSpace(o.BaseUrl),
                "PayPal:Environment must be 'Sandbox' (the only environment the SDK declares) unless PayPal:BaseUrl is set.")
            .Validate(o => string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _),
                "PayPal:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // The options object is built once when the singleton client is first resolved; a rotated secret needs a restart.
        var bound = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();

        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = bound.ClientId ?? string.Empty,
                    ClientSecret = bound.ClientSecret ?? string.Empty
                };
                if (!string.IsNullOrWhiteSpace(bound.BaseUrl))
                {
                    // Verbatim; the token request is resolved through the same server node.
                    options.Server.Default.Sandbox.BaseUrl = bound.BaseUrl.Trim();
                }
                options.Timeout = TimeSpan.FromSeconds(20);   // per attempt; whole calls are bounded by PaymentGateway.CallBudget
                // Logging.LogRequestBody / headers stay at their default (off): request bodies carry card data.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
