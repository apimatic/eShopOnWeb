using System;
using System.Globalization;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section. No value is hard-coded anywhere.</summary>
public class PayPalSettings
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = string.Empty;
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional. When set it is used verbatim as the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the name of every invalid setting (never its value).</summary>
    public string[] Validate()
    {
        var problems = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add($"{SectionName}:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add($"{SectionName}:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3 || !Currency.Trim().All(char.IsLetter))
            problems.Add($"{SectionName}:Currency must be a 3-letter currency code");
        var hasBase = !string.IsNullOrWhiteSpace(BaseUrl);
        if (hasBase && !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:BaseUrl must be an absolute http(s) URL");
        if (string.IsNullOrWhiteSpace(Environment))
            problems.Add($"{SectionName}:Environment is not configured");
        else if (!Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase) && !hasBase)
            problems.Add($"{SectionName}:Environment other than 'sandbox' requires {SectionName}:BaseUrl (the SDK declares no other environment)");
        return problems.ToArray();
    }

    public string NormalizedCurrency => Currency.Trim().ToUpperInvariant();
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Maps the PAYPAL_* environment variables onto the <c>PayPal:</c> keys when those keys are not already supplied
    /// (user-secrets, appsettings or <c>PayPal__*</c> variables win).
    /// </summary>
    public static void AddPayPalEnvironmentFallback(this ConfigurationManager configuration)
    {
        var map = new (string Key, string Variable)[]
        {
            ("ClientId", "PAYPAL_CLIENT_ID"), ("ClientSecret", "PAYPAL_CLIENT_SECRET"),
            ("Environment", "PAYPAL_ENVIRONMENT"), ("Currency", "PAYPAL_CURRENCY"), ("BaseUrl", "PAYPAL_BASE_URL"),
        };
        var fallback = new System.Collections.Generic.Dictionary<string, string?>();
        foreach (var (key, variable) in map)
        {
            var path = $"{PayPalSettings.SectionName}:{key}";
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (string.IsNullOrWhiteSpace(configuration[path]) && !string.IsNullOrWhiteSpace(value))
                fallback[path] = value;
        }
        if (fallback.Count > 0) configuration.AddInMemoryCollection(fallback);
    }

    /// <summary>Binds and validates settings (the host refuses to start when invalid) and registers the single SDK client.</summary>
    public static IServiceCollection AddPayPal(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var problems = settings.Validate();
        if (problems.Length > 0)
            throw new InvalidOperationException("Invalid PayPal configuration: " + string.Join("; ", problems) + ".");

        services.AddSingleton(settings);
        // The options are built once, when the client is first resolved: a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId.Trim(),
                ClientSecret = settings.ClientSecret.Trim(),
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            options.Timeout = TimeSpan.FromSeconds(20);               // per attempt; the whole call is bounded by the gateway. Logging: body/header logging stay at their default (off); bodies carry card numbers.
        })
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });
        services.AddSingleton<IPayPalGateway, PayPalGateway>();
        return services;
    }
}
