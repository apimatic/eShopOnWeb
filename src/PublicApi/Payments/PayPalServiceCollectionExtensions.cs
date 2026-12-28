using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new PayPalSettings();
        configuration.GetSection(PayPalSettings.SectionName).Bind(settings);
        settings.Validate(); // refuse to start on missing credentials, bad currency, unsupported environment

        services.AddSingleton(settings);

        // The options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
            {
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId!,
                    ClientSecret = settings.ClientSecret!
                };

                // Verbatim override for EVERY call (the token request is built from the same server group).
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;

                options.Timeout = TimeSpan.FromSeconds(30); // per attempt; PayPalGateway adds a whole-call budget
                // Card numbers travel in request bodies: never log bodies/headers.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
