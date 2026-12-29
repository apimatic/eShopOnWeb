using System;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Binds the PayPal: section, refuses to start when it is incomplete, and registers the SDK client (singleton:
    /// options are built once, when the client is first resolved, so a rotated secret needs a restart) and payment services.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();
        var problems = options.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join("; ", problems) + ".");

        services.AddSingleton(options);

        services.AddPayPalServerSdkClient(sdk =>
            {
                sdk.Oauth2 = new OAuth2ClientCredentials { ClientId = options.ClientId!.Trim(), ClientSecret = options.ClientSecret!.Trim() };
                // The SDK declares only the Sandbox environment; PayPal:BaseUrl, when set, is used verbatim for every call
                // (the OAuth token request resolves through the same server node).
                if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                    sdk.Server.Default.Sandbox.BaseUrl = options.BaseUrl.Trim();
                sdk.Timeout = TimeSpan.FromSeconds(15);            // per attempt; the whole call is bounded by PaymentBudget
                sdk.Retry = new RetryOptions { MaxRetries = 2 };
                // Request bodies carry card numbers: never log them, and never let PAY_PAL_SERVER_SDK_LOG arm body logging.
                sdk.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    LoggerFactory = NullLoggerFactory.Instance
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<Converge>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<PaymentOrderService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
