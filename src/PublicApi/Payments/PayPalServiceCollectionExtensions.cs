using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalOptions.SectionName);

        // Refuse to start on missing / blank settings instead of failing on the first payment.
        services.AddSingleton<IValidateOptions<PayPalOptions>, PayPalOptionsValidator>();
        services.AddOptions<PayPalOptions>().Bind(section).ValidateOnStart();

        // Settings are read once, when the client is first resolved; rotating the secret needs a restart.
        var settings = section.Get<PayPalOptions>() ?? new PayPalOptions();
        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId ?? string.Empty,
                ClientSecret = settings.ClientSecret ?? string.Empty,
            };
            options.Environment = ServerEnvironment.Sandbox;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // One override point: operation URLs and the OAuth token request resolve through the same node.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            }
            options.Timeout = TimeSpan.FromSeconds(20); // per attempt; PayPalGateway bounds the whole call. LogRequestBody stays at its default (off): bodies carry card numbers.
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
