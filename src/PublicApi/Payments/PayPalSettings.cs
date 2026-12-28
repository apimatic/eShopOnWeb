using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = "sandbox";
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the config key, never a value) when the settings cannot run the integration.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ClientId))
            throw new InvalidOperationException("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret))
            throw new InvalidOperationException("PayPal:ClientSecret is not configured.");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            throw new InvalidOperationException("PayPal:Currency must be a 3-letter ISO currency code.");
        if (new[] { "JPY", "HUF", "TWD", "KRW", "TND", "BHD", "KWD", "OMR", "JOD" }.Contains(Currency.Trim().ToUpperInvariant()))
            throw new InvalidOperationException("PayPal:Currency must be a 2-decimal currency; this integration formats amounts to the cent.");
        var env = (Environment ?? string.Empty).Trim().ToLowerInvariant();
        if (env != "sandbox" && env != "live")
            throw new InvalidOperationException("PayPal:Environment must be 'sandbox' or 'live'.");
        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("PayPal:BaseUrl must be an absolute https URL.");
        }
        else if (env == "live")
        {
            // The SDK only declares a sandbox server; a live host has to be supplied explicitly.
            throw new InvalidOperationException("PayPal:Environment is 'live' but PayPal:BaseUrl is not set; the SDK declares no live host.");
        }
    }

    public string CurrencyCode => Currency.Trim().ToUpperInvariant();
}

public static class PayPalRegistration
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate(); // refuse to start on a missing/blank part

        services.AddSingleton(settings);
        services.AddPayPalServerSdkClient(options =>
            {
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId,
                    ClientSecret = settings.ClientSecret
                };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    // One slot serves the token request and every API call (same server group).
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
                }
                options.Timeout = TimeSpan.FromSeconds(30); // per attempt
                // Logging.LogRequestBody / LogRequestHeaders stay at their default (off): bodies carry card data.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
