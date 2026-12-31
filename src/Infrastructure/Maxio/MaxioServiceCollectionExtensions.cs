using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    // Maxio serves four concurrent requests per site and starts throttling beyond that.
    private const int MAX_CONCURRENT_REQUESTS = 4;

    /// <summary>
    /// Registers Maxio as the billing provider. Settings are validated on first use rather than at startup, so that the
    /// store keeps selling when billing is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.CONFIG_NAME))
            .ValidateDataAnnotations();

        services.AddMemoryCache();
        services.AddHttpClient<MaxioClient>((provider, client) =>
            {
                var options = GetOptions(provider);
                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(60);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:X")));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                MaxConnectionsPerServer = MAX_CONCURRENT_REQUESTS,
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(10)
            });
        services.AddScoped<IBillingGateway, MaxioBillingGateway>();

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
            throw new BillingUnavailableException("Subscription billing is not configured.", ex);
        }
    }
}
