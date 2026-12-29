using System;
using System.Net.Http;
using System.Threading;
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
    private const string HttpClientName = "PayPalServerSdk";

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSettings.SectionName);
        services.Configure<PayPalSettings>(section);
        var settings = section.Get<PayPalSettings>() ?? new PayPalSettings();
        Validate(settings);

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        // Options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(20),                  // per attempt; the gateway owns the 45s call budget
                Retry = new RetryOptions { MaxRetries = 1 },          // writes are never resent on 5xx/transport failure by default
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), // explicit: PAY_PAL_SERVER_SDK_LOG cannot arm body logging
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!; // verbatim; covers the token request too

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }

    private static void Validate(PayPalSettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(s.ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it via user-secrets or the environment.");
        if (string.IsNullOrWhiteSpace(s.Currency) || s.Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter currency code.");
        if (string.IsNullOrWhiteSpace(s.BaseUrl)
            && !string.Equals(s.Environment?.Trim(), "Sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'Sandbox' (the only environment the SDK declares), or PayPal:BaseUrl must be set.");
    }
}
