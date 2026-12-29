using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    public const string HttpClientName = "PayPal";

    /// <summary>
    /// Registers PayPal settings (section "PayPal"), validates them at host start, and builds ONE long-lived SDK client
    /// (its OAuth token cache lives in the client). Secret rotation therefore needs a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services)
    {
        services.AddOptions<PayPalOptions>()
            .BindConfiguration(PayPalOptions.SectionName)
            .ValidateOnStart();
        // Convenience for deployments that only export the PAYPAL_* variables: used only where the PayPal: key is blank.
        services.PostConfigure<PayPalOptions>(o =>
        {
            o.ClientId = Fallback(o.ClientId, "PAYPAL_CLIENT_ID");
            o.ClientSecret = Fallback(o.ClientSecret, "PAYPAL_CLIENT_SECRET");
            o.Environment = Fallback(o.Environment, "PAYPAL_ENVIRONMENT");
            o.Currency = Fallback(o.Currency, "PAYPAL_CURRENCY");
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PayPalOptions>, PayPalOptionsValidator>());

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)   // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<PayPalOptions>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId!.Trim(), ClientSecret = s.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(15),
                // explicit factory: arms nothing from PAY_PAL_SERVER_SDK_LOG; request bodies (card data) are never logged
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), LogRequestBody = false },
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = s.BaseUrl.Trim();   // used verbatim for every call, token request included
            return new PayPalServerSdkClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });

        services.AddSingleton<PayPalApi>();
        services.AddSingleton<KeyedLock>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<SavedCardService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    private static string? Fallback(string? value, string variable) =>
        string.IsNullOrWhiteSpace(value) ? System.Environment.GetEnvironmentVariable(variable) : value;
}
