using System;
using System.Net.Http;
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
        var settings = PayPalOptions.Load(configuration);
        settings.Validate(); // the host refuses to start with a missing/blank credential

        services.AddSingleton<IOptions<PayPalOptions>>(Options.Create(settings));

        // The options object is built once, when the client is first resolved, and captured by the singleton:
        // rotating a secret takes a restart.
        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
                if (settings.BaseUrl is not null)
                {
                    // used verbatim for every call, the OAuth token request included
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
                }
                options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds); // per attempt; the gateway bounds the whole call
                // request bodies carry card data: never log them (DI fills the logger factory, so the SDK's env-var switch is inert)
                options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
