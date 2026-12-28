using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the "PayPal" configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? Environment { get; set; }
    public string? Currency { get; set; }
    /// <summary>Optional. When set it is the API base address for every PayPal call, token request included.</summary>
    public string? BaseUrl { get; set; }
}

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Falls back to the PAYPAL_* environment variables for keys the PayPal section does not supply
    /// (lowest precedence, so user-secrets / appsettings / PayPal__* variables win).
    /// </summary>
    public static void AddPayPalEnvironmentFallback(this IConfigurationBuilder configuration)
    {
        var map = new Dictionary<string, string?>
        {
            ["PayPal:ClientId"] = System.Environment.GetEnvironmentVariable("PAYPAL_CLIENT_ID"),
            ["PayPal:ClientSecret"] = System.Environment.GetEnvironmentVariable("PAYPAL_CLIENT_SECRET"),
            ["PayPal:Environment"] = System.Environment.GetEnvironmentVariable("PAYPAL_ENVIRONMENT"),
            ["PayPal:Currency"] = System.Environment.GetEnvironmentVariable("PAYPAL_CURRENCY"),
        }.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);

        configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = map
        });
    }

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalOptions>()
            .Bind(configuration.GetSection(PayPalOptions.SectionName))
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientId), "PayPal:ClientId is not configured.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ClientSecret), "PayPal:ClientSecret is not configured.")
            .Validate(o => string.Equals(o.Environment?.Trim(), "sandbox", StringComparison.OrdinalIgnoreCase),
                "PayPal:Environment must be 'sandbox' (the only environment this SDK build declares).")
            .Validate(o => o.Currency is { Length: 3 } c && c.All(char.IsLetter), "PayPal:Currency must be a 3-letter currency code.")
            .Validate(o => string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _),
                "PayPal:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // Registered before the SDK extension (which uses TryAdd) so options come from validated settings.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<PayPalOptions>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId!,
                    ClientSecret = settings.ClientSecret!,
                },
                Timeout = TimeSpan.FromSeconds(20), // per attempt; whole-call budget is enforced by PayPalGateway
                Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), // explicit: disables PAY_PAL_SERVER_SDK_LOG
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    RedactedKeys = new[]
                    {
                        "sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password",
                        "refresh_token", "code", "assertion", "client_assertion", "number", "security_code", "expiry"
                    }.ToList(),
                },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Applies to every operation and to the OAuth token request (same server instance).
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim().TrimEnd('/');
            }
            var http = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>()
                .CreateClient(PayPalServerSdk.ServiceCollectionExtensions.HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        // The SDK extension adds the named HttpClient (infinite timeout); its own client registration is skipped.
        services.AddPayPalServerSdkClient()
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<KeyedGate>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
