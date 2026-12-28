using System;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal:" configuration section. No values are hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Fills a missing key from the deployment's PAYPAL_* variables (secrets are never read from files).</summary>
    public void ApplyEnvironmentFallbacks()
    {
        ClientId = Pick(ClientId, "PAYPAL_CLIENT_ID");
        ClientSecret = Pick(ClientSecret, "PAYPAL_CLIENT_SECRET");
        Environment = Pick(Environment, "PAYPAL_ENVIRONMENT");
        Currency = Pick(Currency, "PAYPAL_CURRENCY");
    }

    private static string? Pick(string? current, string variable) =>
        string.IsNullOrWhiteSpace(current) ? System.Environment.GetEnvironmentVariable(variable) : current;

    /// <summary>Returns the problems found; never echoes a value.</summary>
    public string[] Validate()
    {
        var errors = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) errors.Add("PayPal:ClientId is not configured.");
        if (string.IsNullOrWhiteSpace(ClientSecret)) errors.Add("PayPal:ClientSecret is not configured.");
        if (!string.Equals(Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase))
            errors.Add("PayPal:Environment must be 'sandbox' (the only environment the PayPal SDK declares).");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            errors.Add("PayPal:Currency must be a 3-letter ISO currency code.");
        else if (ZeroDecimalCurrencies.Contains(Currency.Trim().ToUpperInvariant()))
            errors.Add("PayPal:Currency: zero-decimal currencies are not supported by this integration.");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            errors.Add("PayPal:BaseUrl must be an absolute URL when set.");
        return errors.ToArray();
    }

    private static readonly string[] ZeroDecimalCurrencies = { "JPY", "HUF", "TWD" };

    public string CurrencyCode => Currency!.Trim().ToUpperInvariant();
}

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.ApplyEnvironmentFallbacks();

        // Fail fast: the host refuses to start with missing/invalid PayPal settings.
        var problems = settings.Validate();
        if (problems.Length > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join(" ", problems));

        services.AddSingleton(Options.Create(settings));
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);

        // The options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim(); // set BEFORE the client is built; covers the token request too
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!,
                ClientSecret = settings.ClientSecret!
            };
            options.Timeout = TimeSpan.FromSeconds(15);            // per attempt
            options.Retry = new RetryOptions { MaxRetries = 2 };   // POSTs are resent only on 408/425/429/503; all writes carry a PayPal-Request-Id
            // Request bodies carry card data: never log them.
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<PayPalRunner>();
        services.AddSingleton<KeyedTurns>();
        services.AddScoped<PaymentService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
