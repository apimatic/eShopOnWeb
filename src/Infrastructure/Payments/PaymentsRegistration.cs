using System;
using System.Net.Http;
using System.Threading;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.Infrastructure;

public static class PaymentsRegistration
{
    /// <summary>
    /// Registers the PayPal client and payment services. Throws at startup (naming the key, never the
    /// value) when the <c>PayPal:</c> settings are unusable. The options are captured once, so a rotated
    /// secret needs a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();
        services.AddSingleton(settings);
        services.AddSingleton<KeyedLocks>();

        const string httpName = "PayPalServerSdk";
        services.AddHttpClient(httpName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var options = new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret },
                // per attempt; the SDK never resends a POST on a 5xx/timeout, the services own that (same request id)
                Timeout = TimeSpan.FromSeconds(30),
            };
            // One override moves the token request and every operation together.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
            // Request bodies carry card data: keep body logging off and the logger factory explicit
            // (an unset factory would let PAY_PAL_SERVER_SDK_LOG=trace force body logging).
            options.Logging = options.Logging with
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>()
            };
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(httpName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddScoped<IOrderPaymentService, OrderPaymentService>();
        services.AddScoped<ISavedCardService, SavedCardService>();
        services.AddScoped<IReconciliationService, ReconciliationService>();
        return services;
    }
}
