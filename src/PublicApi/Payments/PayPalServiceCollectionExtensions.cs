using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Maps the PAYPAL_* environment variables onto the PayPal: configuration keys at the LOWEST priority, so user-secrets,
    /// appsettings and PayPal__* variables all win. Holds no value itself.
    /// </summary>
    public static void AddPayPalEnvironmentFallback(this IConfigurationBuilder configuration)
    {
        var map = new Dictionary<string, string?>
        {
            ["PayPal:ClientId"] = System.Environment.GetEnvironmentVariable("PAYPAL_CLIENT_ID"),
            ["PayPal:ClientSecret"] = System.Environment.GetEnvironmentVariable("PAYPAL_CLIENT_SECRET"),
            ["PayPal:Environment"] = System.Environment.GetEnvironmentVariable("PAYPAL_ENVIRONMENT"),
            ["PayPal:Currency"] = System.Environment.GetEnvironmentVariable("PAYPAL_CURRENCY"),
        };
        var source = new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource
        {
            InitialData = map.Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
        };
        configuration.Sources.Insert(0, source);
    }

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        // Binds and validates now: the host refuses to start on a missing or blank credential, never on the first order.
        var settings = PayPalSettings.Load(configuration);
        services.AddSingleton(Options.Create(settings));

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
            options.Environment = ServerEnvironment.Sandbox;
            // BaseUrl, when set, is the base address of EVERY PayPal call, the token request included.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!;
            options.Timeout = TimeSpan.FromSeconds(30);   // per attempt; whole-call budgets live in PayPalGateway
            // Card data must never reach a log: bodies and headers stay off; card keys are redacted anyway.
            options.Logging = options.Logging with
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                RedactedKeys = options.Logging.RedactedKeys.Concat(new[] { "number", "security_code", "expiry", "name" }).ToList()
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Turns>();
        services.AddSingleton<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
