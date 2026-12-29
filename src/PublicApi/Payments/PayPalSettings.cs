using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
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
    /// <summary>Optional override used verbatim as the API base address for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the configuration key, never a value) when the settings cannot work.</summary>
    public void Validate()
    {
        static void Need(string? v, string key)
        {
            if (string.IsNullOrWhiteSpace(v))
                throw new InvalidOperationException($"{SectionName}:{key} is not configured. Set it via user-secrets or the environment before starting the app.");
        }

        Need(ClientId, nameof(ClientId));
        Need(ClientSecret, nameof(ClientSecret));
        Need(Currency, nameof(Currency));
        if (Currency!.Trim().Length != 3)
            throw new InvalidOperationException($"{SectionName}:{nameof(Currency)} must be a 3-letter ISO currency code.");

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http"))
                throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute http(s) URL.");
        }
        else
        {
            Need(Environment, nameof(Environment));
            if (!string.Equals(Environment!.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{SectionName}:{nameof(Environment)} is not 'sandbox' and the SDK declares no other environment; set {SectionName}:{nameof(BaseUrl)} to target it.");
        }
    }
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Makes the documented PAYPAL_* environment variables feed the <c>PayPal:</c> keys, at the LOWEST
    /// precedence (user-secrets, appsettings and PayPal__* variables win).
    /// </summary>
    public static void AddPayPalEnvironmentFallback(this IConfigurationBuilder config)
    {
        var map = new Dictionary<string, string?>
        {
            ["PayPal:ClientId"] = System.Environment.GetEnvironmentVariable("PAYPAL_CLIENT_ID"),
            ["PayPal:ClientSecret"] = System.Environment.GetEnvironmentVariable("PAYPAL_CLIENT_SECRET"),
            ["PayPal:Environment"] = System.Environment.GetEnvironmentVariable("PAYPAL_ENVIRONMENT"),
            ["PayPal:Currency"] = System.Environment.GetEnvironmentVariable("PAYPAL_CURRENCY"),
            ["PayPal:BaseUrl"] = System.Environment.GetEnvironmentVariable("PAYPAL_BASE_URL"),
        };
        var src = new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = map };
        config.Sources.Insert(0, src);
    }

    public static PayPalSettings AddPayPalPayments(this WebApplicationBuilder builder)
    {
        var settings = builder.Configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate(); // the host refuses to start on a missing / blank credential
        builder.Services.AddSingleton(settings);

        // The client is built once, on first resolution, and captured by the singleton: a rotated secret
        // takes effect after a restart.
        builder.Services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!.Trim(), ClientSecret = settings.ClientSecret!.Trim() };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl; // verbatim; also moves the token request
            options.Timeout = TimeSpan.FromSeconds(25); // per attempt
            options.Logging = new LoggingOptions
            {
                // card data travels in request bodies: never log bodies / headers
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                LoggerFactory = new Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory(),
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        builder.Services.AddSingleton<PayPalGateway>();
        builder.Services.AddSingleton<KeyedTurns>();
        builder.Services.AddScoped<OrderPaymentService>();
        builder.Services.AddScoped<PaymentMethodService>();
        builder.Services.AddScoped<ReconciliationService>();
        return settings;
    }
}
