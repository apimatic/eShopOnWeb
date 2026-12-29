using System;
using System.Net.Http;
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
    private const string HttpClientName = "PayPal";

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate(); // the host refuses to start on a missing/blank setting
        services.AddSingleton(Options.Create(settings));

        // No timeout on the HttpClient itself: options.Timeout bounds each attempt. Connections are recycled so DNS stays fresh.
        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // One long-lived client; options are captured once when it is first resolved (a rotated secret needs a restart).
        services.AddSingleton(sp =>
        {
            var options = new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(30), // per attempt
                // Card numbers travel in request bodies: never log them, and never let the SDK's env switch turn body logging on.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
            };
            // PayPal:BaseUrl, when set, is the base address for every call including the token request (set before construction).
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<KeyedLocks>();
        services.AddSingleton<IPayPalGateway, PayPalGateway>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
