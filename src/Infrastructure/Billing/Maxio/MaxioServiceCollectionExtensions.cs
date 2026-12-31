using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public const string HttpClientName = "Maxio";

    /// <summary>
    /// Adds subscription billing backed by Maxio Advanced Billing. The settings are validated on first use rather than at
    /// startup, so that the rest of the app keeps working where billing is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<MaxioClient>(HttpClientName, (serviceProvider, httpClient) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;

                httpClient.BaseAddress = options.GetBaseAddress();
                httpClient.Timeout = TimeSpan.FromSeconds(30);
                // The spec's BasicAuth scheme: the API key as the user name, and "x" as the password.
                httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x")));
                httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The default loggers write request URIs, and those contain user names.
            .RemoveAllLoggers();

        services.AddScoped<ISubscriptionBillingService, MaxioSubscriptionBillingService>();

        return services;
    }
}
