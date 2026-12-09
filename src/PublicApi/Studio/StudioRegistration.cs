using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioRegistration
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();           // the host refuses to start when a setting is missing or blank

        services.TryAddSingleton(TimeProvider.System);

        // The options object is built once, when the client is first resolved: a rotated ApiKey needs a restart.
        // (Username and Password are read by StaffTokenProvider at issue time and rotate without one.)
        services.AddMindbodyPublicApiClient(options =>
        {
            var s = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();
            options.ApiKey = s.ApiKey;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Production.BaseUrl = s.BaseUrl;     // used verbatim
            options.Timeout = TimeSpan.FromSeconds(8);                      // per attempt; the request budget is StudioBudget
            options.Retry = new RetryOptions { MaxRetries = 2, Delay = TimeSpan.FromMilliseconds(500) };
            // request bodies carry personal data and the studio password: LoggingOptions.LogRequestBody stays at its default (off)
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
