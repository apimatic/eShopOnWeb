using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PaymentServiceCollectionExtensions
{
    /// <summary>Registers PayPal settings (validated at startup), the SDK client and the payment services.</summary>
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<PayPalSettings>()
            .Bind(configuration.GetSection(PayPalSettings.SectionName));

        // Fail fast with a message that names the missing key (never its value).
        var settings = configuration.GetSection(PayPalSettings.SectionName).Get<PayPalSettings>() ?? new PayPalSettings();
        var errors = settings.Validate();
        if (errors.Count > 0)
            throw new InvalidOperationException("PayPal is not configured correctly: " + string.Join(" ", errors));

        services.AddPayPalServerSdkClient(options =>
        {
            options.Environment = ServerEnvironment.Sandbox;
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = settings.ClientId!, ClientSecret = settings.ClientSecret! };
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the gateway bounds the whole call
            // request bodies carry card data: never log them (the DI extension supplies the LoggerFactory)
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false, LogResponseHeaders = false };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl!; // verbatim, token request included
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<Turns>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
