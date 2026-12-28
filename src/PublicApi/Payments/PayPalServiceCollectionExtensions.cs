using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalSettings.SectionName);
        var settings = section.Get<PayPalSettings>() ?? new PayPalSettings();

        // Fail fast: the host refuses to start when a credential/setting is missing, instead of failing on the first payment.
        var validation = new PayPalSettingsValidator().Validate(null, settings);
        if (validation.Failed) throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join(" ", validation.Failures!));

        services.Configure<PayPalSettings>(section);
        services.AddSingleton<IValidateOptions<PayPalSettings>, PayPalSettingsValidator>();

        // The SDK client is a singleton whose options are fixed when it is first resolved (a rotated secret needs a restart).
        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!.Trim(), ClientSecret = settings.ClientSecret!.Trim() };
            // PayPal:BaseUrl, when set, is used verbatim for every call, the token request included.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl.Trim();
            options.Timeout = TimeSpan.FromSeconds(15);   // per attempt; PayPalGateway.CallBudget bounds a whole handler
            // Request bodies carry card numbers: never log them.
            options.Logging = new PayPalServerSdk.Core.Configuration.LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
