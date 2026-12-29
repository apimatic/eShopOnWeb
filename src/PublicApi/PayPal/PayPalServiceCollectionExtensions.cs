using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Servers;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(PayPalOptions.SectionName).Get<PayPalOptions>() ?? new PayPalOptions();

        // Fail fast: a missing/invalid setting stops the host before it serves anything (key names only, never values).
        var problems = options.Validate();
        if (problems.Count > 0)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join("; ", problems) + ".");

        services.AddSingleton(options);
        // The options object below is built once when the client is first resolved; a rotated secret needs a restart.
        services.AddPayPalServerSdkClient(sdk =>
            {
                sdk.Environment = ServerEnvironment.Sandbox;
                sdk.Oauth2 = new OAuth2ClientCredentials { ClientId = options.ClientId!, ClientSecret = options.ClientSecret! };
                if (!string.IsNullOrWhiteSpace(options.BaseUrl))
                    sdk.Server.Default.Sandbox.BaseUrl = options.BaseUrl;   // used for every call, the token request included
                sdk.Timeout = TimeSpan.FromSeconds(15);                      // per attempt; the gateway adds a total budget
                // Logging stays at the SDK defaults: request bodies/headers off (card data), LoggerFactory filled from the host.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<Turns>();
        services.AddSingleton<PayPalGateway>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
