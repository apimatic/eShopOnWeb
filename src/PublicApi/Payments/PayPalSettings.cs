using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override; used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Currencies PayPal does not accept with two decimals.</summary>
    private static readonly string[] NonTwoDecimalCurrencies = { "JPY", "HUF", "TWD" };

    public void Validate()
    {
        static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);

        if (Blank(ClientId)) throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (Blank(ClientSecret)) throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (Blank(Environment)) throw new InvalidOperationException("PayPal:Environment is not configured.");
        if (Blank(Currency)) throw new InvalidOperationException("PayPal:Currency is not configured.");

        Currency = Currency!.Trim().ToUpperInvariant();
        if (Currency.Length != 3) throw new InvalidOperationException("PayPal:Currency must be a 3 letter ISO 4217 code.");
        if (Array.IndexOf(NonTwoDecimalCurrencies, Currency) >= 0)
            throw new InvalidOperationException($"PayPal:Currency {Currency} is not supported (needs a non two-decimal currency format).");

        if (!Blank(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
                throw new InvalidOperationException("PayPal:BaseUrl must be an absolute http(s) URL.");
        }
        else if (!string.Equals(Environment!.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            // The SDK only declares the sandbox environment; any other target must come through PayPal:BaseUrl.
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set to the API base address to use.");
        }
    }
}

public static class PayPalServiceCollectionExtensions
{
    public const string HttpClientName = "PayPalSdk";

    /// <summary>
    /// Binds <c>PayPal:</c> settings (with the PAYPAL_* environment variables as a fallback for unset keys),
    /// refuses to start when they are incomplete, and registers the SDK client and the payment services.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.ClientId = Pick(settings.ClientId, "PAYPAL_CLIENT_ID");
        settings.ClientSecret = Pick(settings.ClientSecret, "PAYPAL_CLIENT_SECRET");
        settings.Environment = Pick(settings.Environment, "PAYPAL_ENVIRONMENT");
        settings.Currency = Pick(settings.Currency, "PAYPAL_CURRENCY");
        settings.Validate(); // fail fast: the host does not start with missing or blank settings

        services.AddSingleton(settings);

        services.AddTransient<PayPalDiagnosticsHandler>();
        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            .AddHttpMessageHandler<PayPalDiagnosticsHandler>();

        // Built once, when first resolved; a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<PayPalSettings>();
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId!, ClientSecret = s.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(20), // per attempt
                Logging = new LoggingOptions
                {
                    // explicit factory so PAY_PAL_SERVER_SDK_LOG can never switch body logging on;
                    // request bodies carry card data and stay off.
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                // the token request is built from the same server object, so this redirects it too
                options.Server.Default.Sandbox.BaseUrl = s.BaseUrl!.Trim();
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PayPalCaller>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    private static string? Pick(string? configured, string envName) =>
        string.IsNullOrWhiteSpace(configured) ? System.Environment.GetEnvironmentVariable(envName) : configured;
}
