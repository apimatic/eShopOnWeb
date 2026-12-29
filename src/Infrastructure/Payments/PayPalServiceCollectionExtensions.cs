using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    // Deployment convention: PAYPAL_* environment variables feed the PayPal: section when it is not set any other way
    // (user-secrets, appsettings, PayPal__* variables all win over these).
    private static readonly (string Variable, string Key)[] EnvironmentMap =
    {
        ("PAYPAL_CLIENT_ID", "PayPal:ClientId"),
        ("PAYPAL_CLIENT_SECRET", "PayPal:ClientSecret"),
        ("PAYPAL_ENVIRONMENT", "PayPal:Environment"),
        ("PAYPAL_CURRENCY", "PayPal:Currency"),
        ("PAYPAL_BASE_URL", "PayPal:BaseUrl"),
    };

    /// <summary>Adds the lowest-precedence configuration source mapping PAYPAL_* variables onto the PayPal: keys.</summary>
    public static void AddPayPalEnvironmentFallback(this IConfigurationBuilder builder)
    {
        var data = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentMap)
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) data[key] = value;
        }
        var source = new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = data };
        builder.Sources.Insert(0, source);
    }

    /// <summary>Registers the PayPal client, gateway and payment service. Throws at startup when settings are missing.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSettings.CONFIG_NAME);
        var settings = section.Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate(); // fail fast: refuse to start rather than discover it on the first payment

        services.Configure<PayPalSettings>(section);

        // The options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim(); // used verbatim for every call, token request included
            // Card data travels in request bodies: never log them (LoggerFactory is filled from the container by the DI extension).
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.TryAddSingleton<PaymentLocks>();
        services.TryAddSingleton<IPayPalGateway, PayPalGateway>();
        services.TryAddScoped<PaymentService>();
        return services;
    }
}
