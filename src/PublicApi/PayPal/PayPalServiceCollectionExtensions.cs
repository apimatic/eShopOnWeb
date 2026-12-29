using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .Validate(s => { s.Validate(); return true; })
            .ValidateOnStart();

        // Fail fast at startup (before serving) when the PayPal configuration is unusable.
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();

        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId.Trim(),
                ClientSecret = settings.ClientSecret.Trim()
            };
            options.Environment = ServerEnvironment.Sandbox;
            options.Timeout = settings.AttemptTimeout;
            // Request bodies carry card data: never log them (the DI extension supplies the container's logger factory).
            options.Logging = options.Logging with
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                // backstop deny-list for form-style bodies; JSON bodies are simply never logged
                RedactedKeys = [.. options.Logging.RedactedKeys, "number", "security_code", "expiry", "card_number", "cvv"]
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim; the OAuth token request resolves through the same server template.
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedLocks>();
        services.AddScoped<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
