using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Per-attempt timeout of one PayPal HTTP request.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Maps the PAYPAL_* environment variables onto the PayPal:* configuration keys, so a deployment can
    /// supply either form. Sources added after this one (e.g. a test settings file) take precedence.
    /// </summary>
    public static IConfigurationBuilder AddPayPalEnvironmentVariables(this IConfigurationBuilder builder)
    {
        var map = new Dictionary<string, string?>();
        void Map(string variable, string key)
        {
            var value = System.Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value)) map[$"{PayPalSettings.SectionName}:{key}"] = value;
        }
        Map("PAYPAL_CLIENT_ID", nameof(PayPalSettings.ClientId));
        Map("PAYPAL_CLIENT_SECRET", nameof(PayPalSettings.ClientSecret));
        Map("PAYPAL_ENVIRONMENT", nameof(PayPalSettings.Environment));
        Map("PAYPAL_CURRENCY", nameof(PayPalSettings.Currency));
        Map("PAYPAL_BASE_URL", nameof(PayPalSettings.BaseUrl));
        return builder.AddInMemoryCollection(map);
    }

    /// <summary>
    /// Registers PayPal as the payment gateway: validated settings (the host refuses to start without them),
    /// one long-lived <see cref="PayPalServerSdkClient"/> and <see cref="PayPalPaymentGateway"/>.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSettings.SectionName);
        services.AddOptions<PayPalSettings>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>();
        services.AddSingleton<IPaymentSettings>(sp => sp.GetRequiredService<IOptions<PayPalSettings>>().Value);
        services.TryAddSingleton(TimeProvider.System);

        // The SDK runs this callback once, when the client is first resolved; the options are then captured in
        // the singleton client, so a rotated secret takes effect on the next process start.
        services.AddPayPalServerSdkClient(options =>
            {
                var settings = section.Get<PayPalSettings>() ?? new PayPalSettings();
                var result = new PayPalSettingsValidator().Validate(null, settings);
                if (result.Failed) throw new OptionsValidationException(PayPalSettings.SectionName, typeof(PayPalSettings), result.Failures);

                // The SDK declares one environment (Sandbox). PayPal:BaseUrl, when set, replaces its address for
                // every call — the OAuth token request resolves through the same server entry.
                options.Environment = ServerEnvironment.Sandbox;
                if (settings.HasBaseUrl)
                {
                    options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!.Trim();
                }

                // Set explicitly so the SDK's own PAY_PAL_SERVER_SDK_OAUTH2_* fallback never applies.
                options.Oauth2 = new OAuth2ClientCredentials
                {
                    ClientId = settings.ClientId!.Trim(),
                    ClientSecret = settings.ClientSecret!.Trim(),
                };

                options.Timeout = AttemptTimeout;

                // Card numbers travel in JSON request bodies, which the SDK never redacts: bodies and headers stay
                // out of the logs. (The SDK registration assigns the container's ILoggerFactory.)
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton: recycle pooled connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<IPaymentGateway, PayPalPaymentGateway>();
        return services;
    }
}
