using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates <c>PayPal:</c> (the host refuses to start when it is incomplete), registers one long-lived SDK client
    /// and the payment services. Credentials are captured once when the client is first resolved; rotating them needs a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new PayPalSettings();
        configuration.GetSection(PayPalSettings.SectionName).Bind(settings);
        settings.Validate();
        services.AddSingleton(Options.Create(settings));

        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = settings.ParsedEnvironment;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
                // PayPal bodies carry card data: never log request bodies
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedLocks>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
