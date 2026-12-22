using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioDependencies
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the subscription billing backend.
    /// Configuration is read from the "Maxio" section (see <see cref="MaxioOptions"/>);
    /// no credential values are hard-coded.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        var options = new MaxioOptions
        {
            ApiKey = section[nameof(MaxioOptions.ApiKey)],
            Subdomain = section[nameof(MaxioOptions.Subdomain)],
            ProductFamilyHandle = section[nameof(MaxioOptions.ProductFamilyHandle)],
            BaseUrl = section[nameof(MaxioOptions.BaseUrl)],
        };

        services.AddSingleton(Options.Create(options));

        // MaxioClient is stateless apart from its HttpClient, so a single long-lived
        // client instance is registered (the handler pools connections).
        services.AddSingleton<IMaxioBillingApi>(serviceProvider =>
        {
            var maxioOptions = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            return new MaxioClient(CreateHttpClient(maxioOptions));
        });

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }

    private static HttpClient CreateHttpClient(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new InvalidOperationException(
                "Subscription billing is not configured: set Maxio:ApiKey to a Maxio API key.");
        }

        var client = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        })
        {
            BaseAddress = options.ResolveBaseAddress(),
            Timeout = TimeSpan.FromSeconds(30),
        };

        // Maxio API authentication: HTTP Basic with the API key as username and "X" as password.
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        return client;
    }
}