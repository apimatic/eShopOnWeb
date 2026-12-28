using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .PostConfigure(s =>
            {
                // The deployment supplies the account through these variables; the PayPal: keys win when set.
                s.ClientId = Pick(s.ClientId, "PAYPAL_CLIENT_ID");
                s.ClientSecret = Pick(s.ClientSecret, "PAYPAL_CLIENT_SECRET");
                s.Environment = Pick(s.Environment, "PAYPAL_ENVIRONMENT");
                s.Currency = Pick(s.Currency, "PAYPAL_CURRENCY");
            })
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>());

        // The SDK client is a singleton built once: secrets are captured at first resolve (rotation = restart).
        services.AddPayPalServerSdkClient(options =>
            {
                // Resolved lazily; the container is not available here, so read the already validated section.
                var s = new PayPalSettings();
                configuration.GetSection(PayPalSettings.SectionName).Bind(s);
                s.ClientId = Pick(s.ClientId, "PAYPAL_CLIENT_ID");
                s.ClientSecret = Pick(s.ClientSecret, "PAYPAL_CLIENT_SECRET");

                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = s.ClientId!, ClientSecret = s.ClientSecret! };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = s.BaseUrl!.Trim();   // verbatim; also drives the token request
                options.Timeout = TimeSpan.FromSeconds(30);                       // per attempt
                options.Logging = new LoggingOptions
                {
                    LoggerFactory = new LoggerFactory(),   // explicit: SDK's env-var driven body logging stays off; cards never logged
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<PaymentLocks>();
        services.AddSingleton<IPayPalGateway, PayPalGateway>();
        services.AddScoped<PaymentService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    private static string? Pick(string? configured, string envVar) =>
        !string.IsNullOrWhiteSpace(configured) ? configured : Environment.GetEnvironmentVariable(envVar);
}
