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
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();   // host refuses to start without every credential part
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.TryAddSingleton(TimeProvider.System);

        var section = configuration.GetSection(MindbodySettings.SectionName);
        services.AddMindbodyPublicApiClient(options =>
        {
            // The key is asked per request, so a rotated key applies without a restart where the source reloads.
            options.ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(section[nameof(MindbodySettings.ApiKey)]);
            options.Timeout = TimeSpan.FromSeconds(8);                   // per attempt; the 25 s request budget is the total
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(300) };
            var baseUrl = section[nameof(MindbodySettings.BaseUrl)];
            if (!string.IsNullOrWhiteSpace(baseUrl))
                options.Server.Default.Production.BaseUrl = baseUrl;     // verbatim override
        });

        services.AddSingleton<MindbodyStaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
