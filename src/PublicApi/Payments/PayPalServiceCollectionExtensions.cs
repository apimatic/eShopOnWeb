using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Binds the <c>PayPal:</c> section, refuses to start when it is unusable, and registers one long-lived SDK client.
    /// The options are built once, when the client is first resolved: a rotated secret needs a restart.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate(); // fail fast, naming the key (never the value)
        services.AddSingleton(settings);

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                // Used verbatim for every call - the OAuth token request resolves through the same server node.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
            options.Timeout = TimeSpan.FromSeconds(15);          // per attempt; whole-call bound is PayPalSettings.CallBudget
            options.Retry = new RetryOptions { MaxRetries = 2 };  // POSTs only resend on 408/425/429/503, all carry PayPal-Request-Id
            options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<PayPalCaller>();
        services.AddScoped<CardService>();
        services.AddScoped<OrderService>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
