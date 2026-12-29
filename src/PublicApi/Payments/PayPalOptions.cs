using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>Bound from the <c>PayPal:</c> configuration section.</summary>
public class PayPalOptions
{
    public const string SectionName = "PayPal";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string Environment { get; set; } = "sandbox";
    public string Currency { get; set; } = string.Empty;
    /// <summary>Optional override, used verbatim as the API base address for every PayPal call (token request included).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the list of configuration problems (key names only, never values).</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ClientId)) problems.Add("PayPal:ClientId is not configured");
        if (string.IsNullOrWhiteSpace(ClientSecret)) problems.Add("PayPal:ClientSecret is not configured");
        if (string.IsNullOrWhiteSpace(Currency) || Currency.Trim().Length != 3)
            problems.Add("PayPal:Currency must be a 3-letter ISO currency code");
        // The generated SDK declares a single environment (Sandbox); any other value can only be reached through PayPal:BaseUrl.
        if (!string.IsNullOrWhiteSpace(Environment)
            && !Environment.Trim().Equals("sandbox", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrWhiteSpace(BaseUrl))
            problems.Add("PayPal:Environment must be 'sandbox' (the SDK declares no other environment) unless PayPal:BaseUrl is set");
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            problems.Add("PayPal:BaseUrl is not an absolute URL");
        return problems;
    }
}

public static class PayPalServiceCollectionExtensions
{
    private const string HttpClientName = "PayPalPayments";

    /// <summary>
    /// Registers PayPal options (fail-fast on missing credentials), the SDK client (singleton: options are read once,
    /// so a rotated secret needs a restart), the gateway and the payment services.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new PayPalOptions();
        configuration.GetSection(PayPalOptions.SectionName).Bind(options);

        var problems = options.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration invalid: " + string.Join("; ", problems) + ".");

        services.AddSingleton(options);

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var o = sp.GetRequiredService<PayPalOptions>();
            var sdkOptions = new PayPalServerSdkClientOptions
            {
                Environment = ServerEnvironment.Sandbox,
                Oauth2 = new OAuth2ClientCredentials { ClientId = o.ClientId.Trim(), ClientSecret = o.ClientSecret.Trim() },
                Timeout = TimeSpan.FromSeconds(20),                      // per attempt
                Retry = new RetryOptions { MaxRetries = 1 },             // POSTs are only re-sent on 408/425/429/503
                // Card numbers travel in request bodies: never log bodies, and pin the logger so that
                // PAY_PAL_SERVER_SDK_LOG=trace cannot switch body logging on.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                }
            };
            if (!string.IsNullOrWhiteSpace(o.BaseUrl))
                sdkOptions.Server.Default.Sandbox.BaseUrl = o.BaseUrl.Trim();

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new PayPalServerSdkClient(http, sdkOptions);
        });

        services.AddSingleton<KeyedLocks>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
