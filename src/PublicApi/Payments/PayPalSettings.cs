using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}

public static class PayPalIntegrationExtensions
{
    private static readonly string[] DefaultRedactedKeys =
    [
        "sig", "signature", "access_token", "apikey", "api_key",
        "client_secret", "password", "refresh_token", "code", "assertion", "client_assertion",
        "number", "card_number", "security_code", "cvv", "cvc", "expiry", "vault_id"
    ];

    public static void AddPayPalEnvironmentMappings(IConfigurationBuilder builder)
    {
        var mapping = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        AddIfPresent(mapping, "PAYPAL_CLIENT_ID", "PayPal:ClientId");
        AddIfPresent(mapping, "PAYPAL_CLIENT_SECRET", "PayPal:ClientSecret");
        AddIfPresent(mapping, "PAYPAL_ENVIRONMENT", "PayPal:Environment");
        AddIfPresent(mapping, "PAYPAL_CURRENCY", "PayPal:Currency");
        AddIfPresent(mapping, "PAYPAL_BASE_URL", "PayPal:BaseUrl");
        if (mapping.Count > 0)
        {
            builder.AddInMemoryCollection(mapping);
        }
    }

    private static void AddIfPresent(IDictionary<string, string?> mapping, string environmentVariable, string configurationKey)
    {
        var value = Environment.GetEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value))
        {
            mapping[configurationKey] = value;
        }
    }

    public static void AddPayPalIntegration(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSettings.SectionName);
        services.AddOptions<PayPalSettings>()
            .Bind(section)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ClientId), "PayPal:ClientId is not configured. Set it via user-secrets or PAYPAL_CLIENT_ID.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ClientSecret), "PayPal:ClientSecret is not configured. Set it via user-secrets or PAYPAL_CLIENT_SECRET.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Environment), "PayPal:Environment is not configured. Set it via user-secrets or PAYPAL_ENVIRONMENT.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Currency), "PayPal:Currency is not configured. Set it via user-secrets or PAYPAL_CURRENCY.")
            .ValidateOnStart();

        var settings = section.Get<PayPalSettings>() ?? new PayPalSettings();
        ValidateStartupSettings(settings);

        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                options.Timeout = TimeSpan.FromSeconds(20);
                options.Retry = new RetryOptions();
                options.Logging = new LoggingOptions
                {
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LogRequestBody = false,
                    RedactedKeys = DefaultRedactedKeys
                };
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId,
                    ClientSecret = settings.ClientSecret
                };

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<PayPalGateway>();
        services.AddSingleton<PaymentOperationCoordinator>();
        services.AddScoped<PaymentService>();
        services.AddHttpContextAccessor();
    }

    public static void ValidateStartupSettings(PayPalSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ClientId))
        {
            throw new InvalidOperationException("PayPal:ClientId is not configured. Set it via user-secrets or PAYPAL_CLIENT_ID.");
        }
        if (string.IsNullOrWhiteSpace(settings.ClientSecret))
        {
            throw new InvalidOperationException("PayPal:ClientSecret is not configured. Set it via user-secrets or PAYPAL_CLIENT_SECRET.");
        }
        if (string.IsNullOrWhiteSpace(settings.Environment))
        {
            throw new InvalidOperationException("PayPal:Environment is not configured. Set it via user-secrets or PAYPAL_ENVIRONMENT.");
        }
        if (!string.Equals(settings.Environment.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox'; this build only targets the PayPal sandbox environment.");
        }
        if (string.IsNullOrWhiteSpace(settings.Currency) || settings.Currency.Trim().Length != 3)
        {
            throw new InvalidOperationException("PayPal:Currency must be a three-letter ISO-4217 currency code. Set it via user-secrets or PAYPAL_CURRENCY.");
        }
    }
}

