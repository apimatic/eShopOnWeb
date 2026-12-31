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
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Registers Maxio as the billing system. Settings are checked on first use rather than at startup, so that the
    /// rest of the application keeps working where billing is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.CONFIG_NAME));
        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((serviceProvider, client) =>
            {
                var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                options.Validate();

                // Basic authentication with the API key as user name and a literal "x" as password.
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = _timeout;
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .AddHttpMessageHandler<MaxioRetryHandler>()
            // The default loggers write full URLs, which contain user names.
            .RemoveAllLoggers();

        return services;
    }
}
