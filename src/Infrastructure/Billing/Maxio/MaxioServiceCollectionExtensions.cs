using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio Advanced Billing. Settings are bound from the
    /// <c>Maxio</c> configuration section (<see cref="MaxioOptions"/>) and validated when billing is first used,
    /// so a deployment without Maxio settings still starts and serves the rest of the application.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection(MaxioOptions.SectionName));

        services.AddMemoryCache();
        services.AddSingleton<KeyedAsyncLock>();
        services.AddTransient<MaxioResilienceHandler>();

        services.AddHttpClient<IMaxioClient, MaxioClient>(client =>
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi");
            })
            // The factory's built-in loggers write full request URLs, which here carry customer references.
            // MaxioClient and MaxioResilienceHandler log the operation and outcome instead.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioResilienceHandler>();

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();

        return services;
    }
}
