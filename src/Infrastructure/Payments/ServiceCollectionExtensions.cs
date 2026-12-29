using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Registers the PayPal client and payment services; throws at startup on missing/blank settings.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        settings.Validate();
        services.AddSingleton(settings);

        // Built once on first resolution and captured by the singleton: a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // one knob: the SDK resolves every call - the OAuth token request included - through it
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            }
            options.Oauth2 = new OAuth2ClientCredentials
            {
                ClientId = settings.ClientId!,
                ClientSecret = settings.ClientSecret!
            };
            options.Timeout = TimeSpan.FromSeconds(20);                // per attempt
            // card data travels in request bodies: body logging stays off (the container's ILoggerFactory is
            // filled in by AddPayPalServerSdkClient, so PAY_PAL_SERVER_SDK_LOG cannot arm it either)
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions
            {
                LogRequestBody = false,
                LogRequestHeaders = false,
                LogResponseHeaders = false
            };
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddSingleton<KeyedLocks>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<IPaymentService, PaymentService>();
        services.AddScoped<ISavedCardService, SavedCardService>();
        return services;
    }
}
