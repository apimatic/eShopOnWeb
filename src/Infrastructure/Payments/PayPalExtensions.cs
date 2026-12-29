using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalExtensions
{
    private const string LiveBaseUrl = "https://api-m.paypal.com";

    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .Validate(s => PayPalSettings.Validate(s) is null, "PayPal configuration is invalid.")
            .ValidateOnStart();

        // Fail fast with an actionable message that never contains a value.
        var bound = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var problem = PayPalSettings.Validate(bound);
        if (problem is not null)
            throw new InvalidOperationException(problem + " Set it with dotnet user-secrets or the environment before starting.");

        // One long-lived SDK client: options (and so the secret) are captured once, a rotated secret needs a restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<PayPalSettings>>().Value;
            var options = new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId!.Trim(), ClientSecret = s.ClientSecret!.Trim() },
                Timeout = TimeSpan.FromSeconds(20), // per attempt; whole calls are bounded by the service's budget
            };
            var baseUrl = !string.IsNullOrWhiteSpace(s.BaseUrl)
                ? s.BaseUrl.Trim()
                : (s.Environment!.Trim().ToLowerInvariant() is "live" or "production" ? LiveBaseUrl : null);
            if (baseUrl is not null)
                options.Server.Default.Sandbox.BaseUrl = baseUrl; // the token request resolves through the same node
            // Request bodies carry card numbers: never log them, and assign the factory so the SDK's
            // PAY_PAL_SERVER_SDK_LOG variable cannot switch body logging on.
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                LoggerFactory = sp.GetRequiredService<ILoggerFactory>()
            };

            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = Timeout.InfiniteTimeSpan
            };
            return new PayPalServerSdkClient(http, options);
        });

        services.AddSingleton<PayPalGateway>();
        services.AddScoped<IPaymentService, PaymentService>();
        return services;
    }
}
