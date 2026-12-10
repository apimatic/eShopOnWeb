using System;
using System.Linq;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    private const string HttpClientName = "Mindbody";

    /// <summary>
    /// Registers the studio features: the <c>Mindbody:</c> settings (the host refuses to start when one is
    /// missing or blank), one long-lived Mindbody SDK client, and the services over it.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                // One attempt; the whole request is bounded by the budget in StudioBudget.
                Timeout = TimeSpan.FromSeconds(10),
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Used verbatim as the API base address.
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<Converge>();
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioClientDirectory>();
        services.AddSingleton<StudioCatalogService>();
        services.AddSingleton<StudioBookingService>();
        return services;
    }

    internal static string[] Missing(MindbodySettings s) => new[]
    {
        (nameof(s.ApiKey), s.ApiKey), (nameof(s.SiteId), s.SiteId),
        (nameof(s.Username), s.Username), (nameof(s.Password), s.Password)
    }.Where(p => string.IsNullOrWhiteSpace(p.Item2)).Select(p => $"{MindbodySettings.SectionName}:{p.Item1}").ToArray();
}

/// <summary>Names the missing keys (never a value) so the operator knows what to set.</summary>
public sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var missing = StudioServiceCollectionExtensions.Missing(options);
        return missing.Length == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail("Not configured: " + string.Join(", ", missing));
    }
}
