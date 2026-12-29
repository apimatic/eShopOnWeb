using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section (user-secrets / environment, never the repo).</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call.</summary>
    public string? BaseUrl { get; set; }
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers the PayPal SDK client (singleton) and the payment services. Refuses to start the host
    /// when credentials/currency are missing or the environment cannot be resolved.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();

        if (string.IsNullOrWhiteSpace(settings.ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(settings.ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured (set it via user-secrets or environment).");
        if (string.IsNullOrWhiteSpace(settings.Currency))
            throw new InvalidOperationException("PayPal:Currency is not configured.");
        var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl.Trim();
        if (baseUrl is null && !string.Equals(settings.Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                "PayPal:Environment must be 'sandbox' unless PayPal:BaseUrl is set (the SDK only declares a sandbox environment).");

        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId,
                ClientSecret = settings.ClientSecret
            };
            // PayPal:BaseUrl, when set, replaces the base for every call (the token request is built from the same server group).
            if (baseUrl is not null)
                options.Server.Default.Sandbox.BaseUrl = baseUrl;
            options.Timeout = TimeSpan.FromSeconds(20);   // per attempt
            // Card data travels in request bodies: never log them.
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
