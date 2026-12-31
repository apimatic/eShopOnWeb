using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class BillingServiceCollectionExtensions
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Adds subscription billing backed by Maxio. The settings are checked when billing is first used, not at
    /// startup, so that the rest of the app keeps working where billing is not configured.
    /// </summary>
    public static IServiceCollection AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddTransient<TransientReadRetryHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = GetOptions(provider);

                // Maxio uses basic authentication with the API key as the user name and "x" as the password.
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x"));

                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = RequestTimeout;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .AddHttpMessageHandler<TransientReadRetryHandler>()
            .RedactLoggedHeaders(new[] { "Authorization" });

        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

    private static MaxioOptions GetOptions(IServiceProvider provider)
    {
        try
        {
            return provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
        }
        catch (OptionsValidationException ex)
        {
            provider.GetRequiredService<ILogger<MaxioBillingGateway>>()
                .LogError("Subscription billing is not configured correctly: {Failures}", ex.Message);
            throw new BillingUnavailableException("Subscription billing is not configured correctly.", ex);
        }
    }
}
