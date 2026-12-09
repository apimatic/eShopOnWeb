using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioRegistration
{
    public static IServiceCollection AddMindbodyStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMindbodyPublicApiClient(options =>
            {
                // Per attempt; the whole-request budget is enforced in MindbodyGateway.
                options.Timeout = TimeSpan.FromSeconds(10);
                // Asked on every request, so a rotated key needs no restart. Never null here: start-up validated it.
                options.ApiKeyProvider = _ => new ValueTask<string?>(configuration[$"{MindbodySettings.SectionName}:ApiKey"]);
                // Request bodies carry personal data and the staff password: never log them.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
                var baseUrl = configuration[$"{MindbodySettings.SectionName}:BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;   // verbatim override
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
