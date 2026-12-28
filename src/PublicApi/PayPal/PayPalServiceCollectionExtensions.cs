using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalServiceCollectionExtensions
{
    private const string HttpClientName = "PayPal";

    /// <summary>
    /// Lets the documented env vars (PAYPAL_CLIENT_ID ...) feed the PayPal: section as the lowest-priority source;
    /// appsettings, user-secrets and PayPal__* variables all override them.
    /// </summary>
    public static void AddPayPalEnvironmentFallback(this ConfigurationManager configuration)
    {
        var data = new Dictionary<string, string?>();
        void Map(string env, string key)
        {
            var v = Environment.GetEnvironmentVariable(env);
            if (!string.IsNullOrWhiteSpace(v)) data[$"{PayPalSettings.SectionName}:{key}"] = v;
        }
        Map("PAYPAL_CLIENT_ID", nameof(PayPalSettings.ClientId));
        Map("PAYPAL_CLIENT_SECRET", nameof(PayPalSettings.ClientSecret));
        Map("PAYPAL_ENVIRONMENT", nameof(PayPalSettings.Environment));
        Map("PAYPAL_CURRENCY", nameof(PayPalSettings.Currency));
        configuration.Sources.Insert(0, new Microsoft.Extensions.Configuration.Memory.MemoryConfigurationSource { InitialData = data });
    }

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .Validate(s => PayPalSettings.Validate(s).Length == 0, "PayPal settings are invalid.")
            .ValidateOnStart();

        // Fail fast with the exact key names (never values) rather than a generic options message.
        var bound = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var problems = PayPalSettings.Validate(bound);
        if (problems.Length > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join(" ", problems));

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // The client is built once (options are captured), so a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<PayPalSettings>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Timeout = TimeSpan.FromSeconds(15),            // per attempt; whole-call budgets live in PayPalGateway
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,                    // request bodies carry card numbers
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
                Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId.Trim(), ClientSecret = s.ClientSecret.Trim() },
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = s.BaseUrl.Trim();   // verbatim, also used for the token request

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, options);
        });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
