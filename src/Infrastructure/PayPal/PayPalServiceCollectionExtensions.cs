using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.PayPal;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>
    /// Registers PayPal payments. Settings come from the "PayPal" configuration section (user-secrets or the environment);
    /// the host refuses to start when they are missing or invalid.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>();
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // The SDK client is a singleton: this callback runs once, so a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
            {
                var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>()
                    ?? throw new InvalidOperationException("PayPal configuration section is missing.");
                options.Environment = ServerEnvironment.Sandbox;
                options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim().TrimEnd('/');
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the gateway adds a whole-call budget
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<IPaymentGateway, PayPalGateway>();
        services.AddSingleton<IKeyedTurns, KeyedTurns>();
        services.AddScoped<PaymentOrderService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }
}
