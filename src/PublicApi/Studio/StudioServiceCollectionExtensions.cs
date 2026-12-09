using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Mindbody:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.SiteId), "Mindbody:SiteId is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Username), "Mindbody:Username is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Password), "Mindbody:Password is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Mindbody:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();   // a missing secret stops the host here, not on the first shopper's request

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                var section = configuration.GetSection(MindbodySettings.SectionName);
                var s = section.Get<MindbodySettings>() ?? new MindbodySettings();
                // The key is asked for on every request, so a rotated key needs no restart.
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(section[nameof(MindbodySettings.ApiKey)]);
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                    options.Server.Default.Production.BaseUrl = s.BaseUrl!;   // used verbatim
                options.Timeout = TimeSpan.FromSeconds(8);                    // per attempt; the request budget is 25 s in total
                options.Retry = new MindbodyPublicApi.Core.Configuration.RetryOptions { MaxRetries = 1 };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),   // follow DNS changes in a process that runs for weeks
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioStore>();
        services.AddSingleton<StudioService>();
        return services;
    }
}
