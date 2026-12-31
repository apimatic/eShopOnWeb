using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioDependencies
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddMemoryCache();
        services.AddTransient(_ => new MaxioRetryHandler());

        services.AddHttpClient<MaxioApiClient>((provider, client) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                // Without configuration the client is left unset and every call reports "not configured".
                if (settings.IsConfigured && settings.TryGetBaseAddress(out var baseAddress))
                {
                    client.BaseAddress = baseAddress;
                    // BasicAuth of the specification: the API key as user name, "x" as password.
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                        Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey!.Trim()}:x")));
                }
            })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The default HTTP client logs include full URIs, which carry user references.
            .RemoveAllLoggers();

        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        return services;
    }
}
