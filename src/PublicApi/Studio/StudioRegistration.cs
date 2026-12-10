using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioRegistration
{
    /// <summary>Per-endpoint wall-clock budget; every SDK call of one request shares it.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(20);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .Validate(s => MindbodySettings.IsValid(s, out _), "Mindbody settings missing or blank (Mindbody:ApiKey, SiteId, Username, Password; BaseUrl optional)")
            .ValidateOnStart();

        // Fail fast with a message that names the keys (never the values).
        var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
        if (!MindbodySettings.IsValid(settings, out var error))
            throw new InvalidOperationException(error);

        services.AddSingleton<MindbodyPublicApiClient>(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodySettings>>();
            var s = monitor.CurrentValue;

            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = System.Threading.Timeout.InfiniteTimeSpan,
            };

            var options = new MindbodyPublicApiClientOptions
            {
                // read on every request so a rotated key is picked up without a restart
                ApiKeyProvider = _ => new System.Threading.Tasks.ValueTask<string?>(monitor.CurrentValue.ApiKey),
                // per attempt; the whole request is bounded by RequestBudget
                Timeout = TimeSpan.FromSeconds(8),
                // reads are re-sent once by the SDK; writes (all POST) are never re-sent by it
                Retry = new RetryOptions { MaxRetries = 1 },
                // request bodies carry personal data: never log them, and ignore MINDBODY_PUBLIC_API_LOG
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };

            // Mindbody:BaseUrl, when set, is used verbatim instead of the public address.
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Production.BaseUrl = s.BaseUrl;

            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
