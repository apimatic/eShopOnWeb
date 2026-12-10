using System;
using System.Collections.Generic;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.Infrastructure.Payments.PayPal;

public static class PayPalServiceCollectionExtensions
{
    /// <summary>Environment variables a deployment may set instead of <c>PayPal__*</c> keys, mapped onto the <c>PayPal:</c> section.</summary>
    private static readonly IReadOnlyDictionary<string, string> EnvironmentVariableKeys = new Dictionary<string, string>
    {
        ["PAYPAL_CLIENT_ID"] = $"{PayPalSettings.SectionName}:{nameof(PayPalSettings.ClientId)}",
        ["PAYPAL_CLIENT_SECRET"] = $"{PayPalSettings.SectionName}:{nameof(PayPalSettings.ClientSecret)}",
        ["PAYPAL_ENVIRONMENT"] = $"{PayPalSettings.SectionName}:{nameof(PayPalSettings.Environment)}",
        ["PAYPAL_CURRENCY"] = $"{PayPalSettings.SectionName}:{nameof(PayPalSettings.Currency)}",
        ["PAYPAL_BASE_URL"] = $"{PayPalSettings.SectionName}:{nameof(PayPalSettings.BaseUrl)}",
    };

    /// <summary>
    /// Maps the <c>PAYPAL_*</c> environment variables (when set and non-blank) onto the <c>PayPal:</c>
    /// configuration keys. Values are read from the process environment at startup; nothing is persisted.
    /// </summary>
    public static IConfigurationBuilder AddPayPalEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        var values = new Dictionary<string, string?>();
        foreach (var (variable, key) in EnvironmentVariableKeys)
        {
            var value = Environment.GetEnvironmentVariable(variable);
            if (!string.IsNullOrWhiteSpace(value))
            {
                values[key] = value;
            }
        }

        return values.Count == 0 ? configuration : configuration.AddInMemoryCollection(values);
    }

    /// <summary>
    /// Registers the PayPal-backed payment flows: validated <see cref="PayPalSettings"/> (the host refuses
    /// to start when a credential is missing), the SDK client, the gateway, the claim store and the
    /// order/saved-card/reconciliation services.
    /// </summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>();
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // The SDK runs this callback once, when the client is first resolved; settings are read from the
        // live configuration then (a rotated secret takes effect after a restart).
        services.AddPayPalServerSdkClient(options => ConfigureClient(options, ReadValidatedSettings(configuration)))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The SDK client is a singleton: recycle pooled connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<IPaymentGateway, PayPalPaymentGateway>();
        services.AddScoped<IPaymentOperationStore, EfPaymentOperationStore>();
        services.AddScoped<OrderPaymentService>();
        services.AddScoped<SavedCardService>();
        services.AddScoped<ReconciliationService>();
        return services;
    }

    internal static void ConfigureClient(PayPalServerSdkClientOptions options, PayPalSettings settings)
    {
        options.Environment = settings.ResolveEnvironment();

        // Set explicitly so the SDK's own PAY_PAL_SERVER_SDK_OAUTH2_* environment fallback is never consulted.
        options.Oauth2 = new OAuth2ClientCredentials
        {
            ClientId = settings.ClientId!.Trim(),
            ClientSecret = settings.ClientSecret!.Trim(),
        };

        if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            // The SDK has one server group ("Default"); the OAuth token request resolves through it too, so this
            // override is the base address for every PayPal call, including the credential request.
            options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
        }

        options.Timeout = settings.AttemptTimeout;
        options.Retry = new RetryOptions { MaxRetries = settings.MaxRetries };

        // Card numbers travel in JSON request bodies: never log bodies or headers (the Authorization header
        // carries the client secret on the token request). The container's ILoggerFactory is assigned by the
        // SDK's registration, which also disables the PAY_PAL_SERVER_SDK_LOG environment switch.
        options.Logging = options.Logging with
        {
            LogRequestBody = false,
            LogRequestHeaders = false,
            LogResponseHeaders = false,
        };
    }

    private static PayPalSettings ReadValidatedSettings(IConfiguration configuration)
    {
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var result = new PayPalSettingsValidator().Validate(null, settings);
        if (result.Failed)
        {
            throw new OptionsValidationException(PayPalSettings.SectionName, typeof(PayPalSettings), result.Failures);
        }

        return settings;
    }
}
