using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.Hooks;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentsServiceCollectionExtensions
{
    private const string HttpClientName = "PayPal";

    /// <summary>
    /// Makes the documented PAYPAL_* variables available as PayPal:* settings at the lowest precedence,
    /// so user-secrets / appsettings / PayPal__* variables still win. Only names are referenced here.
    /// </summary>
    public static void AddPayPalEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        var map = new[]
        {
            ("PAYPAL_CLIENT_ID", "PayPal:ClientId"), ("PAYPAL_CLIENT_SECRET", "PayPal:ClientSecret"),
            ("PAYPAL_ENVIRONMENT", "PayPal:Environment"), ("PAYPAL_CURRENCY", "PayPal:Currency"), ("PAYPAL_BASE_URL", "PayPal:BaseUrl")
        };
        var data = map.Select(m => (Key: m.Item2, Value: Environment.GetEnvironmentVariable(m.Item1)))
            .Where(m => !string.IsNullOrWhiteSpace(m.Value))
            .ToDictionary(m => m.Key, m => m.Value);
        configuration.Sources.Insert(0, new MemoryConfigurationSource { InitialData = data });
    }

    /// <summary>Binds and validates <c>PayPal:</c> (the host refuses to start when it is incomplete) and registers the payment services.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        var problems = options.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join(" ", problems));

        services.Configure<PayPalOptions>(configuration.GetSection(PayPalOptions.SectionName));

        services.AddHttpClient(HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan)   // options.Timeout bounds each attempt
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // One long-lived client (it owns the OAuth token cache). Options are captured once: a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var loggerFactory = sp.GetRequiredService<ILoggerFactory>();
            var log = loggerFactory.CreateLogger("PayPal");
            var sdk = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = options.ClientId!, ClientSecret = options.ClientSecret! },
                Timeout = TimeSpan.FromSeconds(30),
                Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false },
                Hooks =
                [
                    SdkHook.OnResponse((response, ctx) =>
                    {
                        if (!response.IsSuccessStatusCode && response.Headers.TryGetValues("PayPal-Debug-Id", out var ids))
                            log.LogWarning("PayPal {Method} {Path} -> {Status}, PayPal-Debug-Id {DebugId}",
                                ctx.Method, ctx.Uri.AbsolutePath, (int)response.StatusCode, ids.FirstOrDefault());
                    })
                ]
            };
            // Verbatim override for every call, token request included (the SDK builds both from this node).
            if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                sdk.Server.Default.Sandbox.BaseUrl = options.BaseUrl!;
            return new PayPalServerSdkClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), sdk);
        });

        services.AddSingleton<Turns>();
        services.AddScoped<IPayPalGateway, PayPalGateway>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
