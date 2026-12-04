using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        // Throws at startup, naming the missing keys, when any credential is missing or blank.
        var settings = MindbodySettings.Load(configuration);
        services.AddSingleton(settings);
        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                // Per attempt; reads are resent by the SDK, writes never are (see MindbodyGateway).
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 1 };
                // Request bodies carry client personal data: they are never logged (LogRequestBody stays off).
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<ClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}
