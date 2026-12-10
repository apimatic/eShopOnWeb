using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public sealed class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Throws (naming the configuration key, never a value) when a required setting is missing.</summary>
    public void Validate()
    {
        Require(ClientId, nameof(ClientId));
        Require(ClientSecret, nameof(ClientSecret));
        Require(Environment, nameof(Environment));
        Require(Currency, nameof(Currency));
        if (Currency.Trim().Length != 3)
        {
            throw new InvalidOperationException($"{SectionName}:{nameof(Currency)} must be a 3-letter ISO 4217 code.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            {
                throw new InvalidOperationException($"{SectionName}:{nameof(BaseUrl)} must be an absolute URL.");
            }
        }
        else if (!Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase))
        {
            // The SDK ships a single (sandbox) environment; any other target must be addressed with an explicit BaseUrl.
            throw new InvalidOperationException(
                $"{SectionName}:{nameof(Environment)} is not 'sandbox' and the SDK has no other environment; set {SectionName}:{nameof(BaseUrl)} explicitly.");
        }
    }

    private static void Require(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{SectionName}:{name} is not configured. Set it via user-secrets, environment or your secret store.");
        }
    }
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Registers the PayPal SDK client (singleton) and the payment services. Fails at startup on bad configuration.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        options.Validate();
        options.ClientId = options.ClientId.Trim();
        options.Currency = options.Currency.Trim().ToUpperInvariant();
        services.AddSingleton(options);

        services.AddPayPalServerSdkClient(o =>
            {
                o.Oauth2 = new OAuth2ClientCredentials { ClientId = options.ClientId, ClientSecret = options.ClientSecret };
                // Per attempt bound; the SDK never resends POSTs, the service layer owns write retries.
                o.Timeout = TimeSpan.FromSeconds(30);
                if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                {
                    o.Server.Default.Sandbox.BaseUrl = options.BaseUrl!;
                }
                // Card numbers travel in request bodies: never log them.
                o.Logging = o.Logging with { LogRequestBody = false, LogRequestHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPlacementService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
