using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public static class PayPalServiceCollectionExtensions
{
    public static IServiceCollection AddPayPalPayments(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(PayPalOptions.SectionName);
        services.AddOptions<PayPalOptions>().Bind(section).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PayPalOptions>, PayPalOptionsValidator>());

        // Fail fast, before the host starts: every credential part is checked, not only presence of the section.
        var bound = section.Get<PayPalOptions>() ?? new PayPalOptions();
        var result = new PayPalOptionsValidator().Validate(null, bound);
        if (result.Failed)
            throw new InvalidOperationException("PayPal configuration is invalid: " + string.Join(" ", result.Failures!));

        // The SDK client is a singleton; options are built once when it is first resolved,
        // so a rotated secret takes effect after a restart.
        services.AddPayPalServerSdkClient(options =>
        {
            options.Oauth2 = new OAuth2ClientCredentials { ClientId = bound.ClientId!, ClientSecret = bound.ClientSecret! };
            options.Timeout = TimeSpan.FromSeconds(20);   // per attempt; each endpoint also enforces an overall budget
            if (!string.IsNullOrWhiteSpace(bound.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = bound.BaseUrl!.Trim();   // verbatim; also used for the token request
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<PayPalGateway>();
        services.AddSingleton<KeyedLocks>();
        services.AddScoped<PaymentService>();
        return services;
    }
}
