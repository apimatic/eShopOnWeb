using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioSetup
{
    /// <summary>Registers the Mindbody client and the studio services. Refuses to start without the settings.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodyOptions>, MindbodyOptionsValidator>();
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        // The configure callback runs once, when the client is first resolved: ApiKey and BaseUrl are
        // captured then (a rotated key needs a restart). The staff user token is re-issued separately.
        services.AddMindbodyPublicApiClient(options =>
            {
                var section = configuration.GetSection(MindbodyOptions.SectionName);
                options.ApiKey = section["ApiKey"];
                var baseUrl = section["BaseUrl"];
                if (!string.IsNullOrWhiteSpace(baseUrl))
                    options.Server.Default.Production.BaseUrl = baseUrl;
                options.Timeout = TimeSpan.FromSeconds(8);          // per attempt; the 20 s budget is the total
                options.Retry = new RetryOptions { MaxRetries = 1 }; // reads only: POST is never resent by the SDK
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StudioMindbody>();
        services.AddScoped<StudioClaims>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioClassService>();
        services.AddScoped<StudioAppointmentService>();
        services.AddScoped<StudioTrainerService>();
        return services;
    }
}
