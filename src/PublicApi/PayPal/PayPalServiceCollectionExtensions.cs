using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        // the deployment variables named by the task fill any key the PayPal: section leaves blank
        settings.ClientId = Blank(settings.ClientId) ?? configuration["PAYPAL_CLIENT_ID"];
        settings.ClientSecret = Blank(settings.ClientSecret) ?? configuration["PAYPAL_CLIENT_SECRET"];
        settings.Environment = Blank(settings.Environment) ?? configuration["PAYPAL_ENVIRONMENT"];
        settings.Currency = Blank(settings.Currency) ?? configuration["PAYPAL_CURRENCY"];

        // Refuse to start on a missing/blank credential (key names only in the message, never values).
        var problems = settings.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join(" ", problems));

        services.AddSingleton(settings);

        // Options are built once, when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!,
                ClientSecret = settings.ClientSecret!
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();   // verbatim, token request included

            options.Timeout = TimeSpan.FromSeconds(30);   // per attempt; handlers add a whole-call budget
            // Card data travels in request bodies: never log them, and pin the logger so
            // PAY_PAL_SERVER_SDK_LOG=trace cannot switch body logging on.
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<PayPalCaller>();
        services.AddScoped<PaymentService>();
        services.AddScoped<PaymentMethodService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>Whole-call ceiling for a handler; writes run on this alone so a hang-up never cuts them.</summary>
    public static CancellationTokenSource Budget() => new(TimeSpan.FromSeconds(90));
}
