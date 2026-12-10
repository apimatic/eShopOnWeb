using System;
using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>
/// Settings bound from the <c>PayPal:</c> configuration section (user-secrets / environment, never appsettings).
/// </summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws when a required value is missing. Messages name the key, never a value.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it via user-secrets or environment configuration.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it via user-secrets or environment configuration.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            throw new InvalidOperationException("PayPal:Currency is not configured or is not a 3-letter ISO currency code.");
        if (string.IsNullOrWhiteSpace(Environment)
            || !string.Equals(Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox' (the only environment the PayPal SDK declares).");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException("PayPal:BaseUrl, when set, must be an absolute URL.");
    }

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Registers settings (validated now, so the host refuses to start without them), the SDK client and the payment services.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();
        services.AddSingleton(settings);

        // The options callback runs once when the client is first resolved; the client is a singleton, so a rotated
        // secret needs a process restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!,
                ClientSecret = settings.ClientSecret!,
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used by the token request as well as every API call.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.TrimEnd('/');
            }
            options.Timeout = TimeSpan.FromSeconds(10);   // per attempt; the gateway enforces the total budget
            // Request bodies carry card data: never logged. (The DI extension fills LoggerFactory from the host, so the
            // PAY_PAL_SERVER_SDK_LOG variable cannot switch body logging on.)
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddScoped<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<SavedCardService>();
        return services;
    }

    public static string Money(decimal amount) => amount.ToString("F2", CultureInfo.InvariantCulture);
}
