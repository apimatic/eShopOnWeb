using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public const string HttpClientName = "PayPal";

    /// <summary>Binds "PayPal:" settings (validated at startup) and registers the singleton SDK client and the payment services.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>();
        services.AddOptions<PayPalSettings>().Bind(configuration.GetSection(PayPalSettings.SectionName)).ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)   // per-attempt bound is options.Timeout
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // Built once when first resolved and held by the singleton: a rotated secret takes effect after a restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<PayPalSettings>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId!.Trim(), ClientSecret = s.ClientSecret!.Trim() },
                Timeout = TimeSpan.FromSeconds(20),                         // per attempt
                Retry = new RetryOptions { MaxRetries = 2 },                // reads/DELETE only; POSTs are replayed by PayPalGateway under the same PayPal-Request-Id
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,                                 // request bodies carry card numbers
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = s.BaseUrl.Trim();  // used for every call, including the token request
            return new PayPalServerSdkClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<KeyedGate>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
