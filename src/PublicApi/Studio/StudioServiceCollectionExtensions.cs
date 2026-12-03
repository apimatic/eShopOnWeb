using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMindbodyPublicApiClient(options =>
            {
                // Built once, when the client is first resolved. The API key is read through a provider so a
                // rotated key applies without a restart; the staff credentials are re-read at every token issue.
                // (ApiKey is also set: the SDK's own check wants one configured credential.)
                var section = configuration.GetSection(MindbodyOptions.SECTION);
                var first = section.Get<MindbodyOptions>() ?? new MindbodyOptions();
                options.ApiKey = first.ApiKey;
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(section[nameof(MindbodyOptions.ApiKey)]);
                if (!string.IsNullOrWhiteSpace(first.BaseUrl))
                    options.Server.Default.Production.BaseUrl = first.BaseUrl!;
                options.Timeout = TimeSpan.FromSeconds(8);                // per attempt
                options.Retry = new RetryOptions { MaxRetries = 1 };       // reads only; writes pass MaxRetries = 0
                options.Logging = new LoggingOptions { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddSingleton<StudioCatalogService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }
}
