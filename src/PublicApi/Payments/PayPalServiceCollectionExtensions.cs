using System;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Registers PayPal settings (validated now: the host refuses to start without them), the SDK client and the payment services.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = new PayPalSettings();
        configuration.GetSection(PayPalSettings.SectionName).Bind(settings);
        settings.Validate();
        services.AddSingleton(settings);

        const string httpClientName = "PayPalServerSdk.Client";
        services.AddHttpClient(httpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // Options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(30),       // per attempt; reads keep the default retries, writes pass SendOnce
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),   // explicit, so PAY_PAL_SERVER_SDK_LOG cannot arm body logging
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // One server group; applies to every call including the OAuth token request.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
            }
            return new PayPalServerSdkClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(httpClientName), options);
        });

        services.AddSingleton<OrderLocks>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
