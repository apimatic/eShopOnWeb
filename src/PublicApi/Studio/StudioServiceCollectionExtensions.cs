using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio integration. The <c>Mindbody:</c> settings are required: the host refuses to start
    /// when one is missing or blank, naming the key (never its value).
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MindbodySettings.SectionName);
        services.AddOptions<MindbodySettings>().Bind(section);

        var settings = section.Get<MindbodySettings>() ?? new MindbodySettings();
        if (Blank(settings) is { } key)
            throw new InvalidOperationException($"{MindbodySettings.SectionName}:{key} is not configured. " +
                "Set it with user-secrets or your secret store before starting the app.");

        services.TryAddSingleton(TimeProvider.System);

        // The client is a singleton built once, when first resolved: a changed secret needs a restart.
        // Its HttpClient recycles connections so a DNS change is seen by a process that runs for weeks.
        services.AddMindbodyPublicApiClient(options =>
            {
                options.ApiKey = settings.ApiKey;
                options.Environment = ServerEnvironment.Production;

                // Verbatim override of the API base address, when set.
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;

                // Per attempt. The whole request has its own budget (StudioService).
                options.Timeout = TimeSpan.FromSeconds(8);
                options.Retry = new RetryOptions { MaxRetries = 2 };

                // Request bodies hold personal data and the staff login: Logging.LogRequestBody stays off (its
                // default), and Add...Client assigns the host's logger so the SDK's log environment variable is not armed.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioService>();
        return services;
    }

    private static string? Blank(MindbodySettings s)
    {
        if (string.IsNullOrWhiteSpace(s.ApiKey)) return nameof(s.ApiKey);
        if (string.IsNullOrWhiteSpace(s.SiteId)) return nameof(s.SiteId);
        if (string.IsNullOrWhiteSpace(s.Username)) return nameof(s.Username);
        if (string.IsNullOrWhiteSpace(s.Password)) return nameof(s.Password);
        return null;
    }
}
