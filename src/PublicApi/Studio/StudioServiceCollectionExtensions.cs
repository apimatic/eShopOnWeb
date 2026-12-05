using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);

        // The host refuses to start when a credential is missing or blank.
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>().Bind(section).ValidateOnStart();

        services.AddMindbodyPublicApiClient(options =>
            {
                // Runs once, when the client is first resolved; a rotated secret needs a restart.
                var s = section.Get<MindbodySettings>() ?? new MindbodySettings();
                options.ApiKey = s.ApiKey;
                // Per ATTEMPT. The whole-request budget is StudioService.RunAsync; only reads are resent.
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 1 };
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Production.BaseUrl = s.BaseUrl; // used verbatim
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }
}
