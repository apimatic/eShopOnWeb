using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Registration helpers for the Maxio Advanced Billing integration.
/// </summary>
public static class MaxioBillingExtensions
{
    /// <summary>
    /// Binds the <c>Maxio</c> configuration section and registers
    /// <see cref="ISubscriptionBillingClient"/> as a typed <see cref="IHttpClientFactory"/>
    /// client authenticated against the configured Maxio site.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient<ISubscriptionBillingClient, MaxioBillingClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;

            client.BaseAddress = options.ResolveBaseUrl();
            client.Timeout = TimeSpan.FromSeconds(30);

            var apiKey = options.ApiKey;
            if (string.IsNullOrWhiteSpace(apiKey))
            {
                throw new BillingConfigurationException(
                    $"{MaxioOptions.SectionName}:ApiKey is not configured. Provide the Maxio API key via user secrets or environment variables.");
            }

            // Maxio (Chargify-compatible) API keys authenticate via HTTP Basic:
            // the API key is the username and any non-empty placeholder is the password.
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{apiKey}:x"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi (+https://github.com/dotnet-architecture/eShopOnWeb) MaxioBilling/1.0");
        });

        return services;
    }
}