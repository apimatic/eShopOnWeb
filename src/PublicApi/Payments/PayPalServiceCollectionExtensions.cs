using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Lets the environment variables PAYPAL_CLIENT_ID / PAYPAL_CLIENT_SECRET / PAYPAL_ENVIRONMENT /
    /// PAYPAL_CURRENCY feed the PayPal: section. Added with the lowest priority, so user-secrets,
    /// appsettings and PayPal__* variables win.
    /// </summary>
    public static void AddPayPalEnvironmentVariables(this IConfigurationBuilder config)
    {
        var map = new Dictionary<string, string?>
        {
            ["PayPal:ClientId"] = Environment.GetEnvironmentVariable("PAYPAL_CLIENT_ID"),
            ["PayPal:ClientSecret"] = Environment.GetEnvironmentVariable("PAYPAL_CLIENT_SECRET"),
            ["PayPal:Environment"] = Environment.GetEnvironmentVariable("PAYPAL_ENVIRONMENT"),
            ["PayPal:Currency"] = Environment.GetEnvironmentVariable("PAYPAL_CURRENCY"),
        }.Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value);

        config.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = map });
    }

    /// <summary>Registers the PayPal SDK client and the payment services. Refuses to start on bad configuration.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        var problems = settings.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join("; ", problems) + ".");
        settings.Currency = settings.Currency!.Trim().ToUpperInvariant();

        services.AddSingleton(settings);

        // The options lambda runs once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
                options.Timeout = TimeSpan.FromSeconds(30); // per attempt
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    // verbatim base for every call - the token request resolves through the same server group
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
                // Card data is carried in request bodies: never log bodies/headers, defence in depth on key names.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedKeys = ["sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password",
                        "refresh_token", "code", "assertion", "client_assertion", "number", "security_code", "expiry", "name"],
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedLock>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
