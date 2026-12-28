using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    private const string HttpClientName = "PayPalServerSdk.Api";

    /// <summary>
    /// Registers the PayPal client and the payment services. Settings are validated here, so a host with missing
    /// credentials refuses to start instead of failing on the first payment. The SDK client is a singleton built once,
    /// so a rotated secret takes effect after a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, PayPalSettings settings)
    {
        settings.Validate();
        services.AddSingleton(settings);

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)   // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret },
                Timeout = TimeSpan.FromSeconds(20),
                // Assigned explicitly so PAY_PAL_SERVER_SDK_LOG can never switch on body logging (bodies carry card data).
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false },
            };
            if (settings.BaseUrl is not null)
            {
                // Used for every call, the OAuth token request included: it resolves through the same server node.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
