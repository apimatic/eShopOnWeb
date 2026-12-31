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
    /// <summary>
    /// Registers Maxio Advanced Billing as the <see cref="IBillingGateway"/>. Missing settings do not stop
    /// the application: the rest of the store keeps working and billing calls report it is not configured.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddMemoryCache();
        services.AddSingleton<MaxioConcurrencyLimiter>();
        services.AddTransient<MaxioResilienceHandler>(sp =>
            new MaxioResilienceHandler(sp.GetRequiredService<MaxioConcurrencyLimiter>()));

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((sp, client) =>
            {
                // Bounds a whole operation, retries included.
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
                if (settings.Problems().Count > 0)
                {
                    return;
                }

                client.BaseAddress = settings.ResolveBaseAddress();
                // HTTP Basic: the API key is the user name and the password is the literal "X".
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.ASCII.GetBytes($"{settings.ApiKey}:X")));
            })
            .AddHttpMessageHandler<MaxioResilienceHandler>()
            // The default request logging records full URLs, which contain customer references.
            .RemoveAllLoggers();

        return services;
    }
}
