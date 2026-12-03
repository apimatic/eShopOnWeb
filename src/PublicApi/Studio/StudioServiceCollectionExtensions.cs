using System;
using System.Net.Http;
using System.Threading;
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
    private const string HttpClientName = "MindbodyStudio";

    /// <summary>One incoming request may spend at most this long on Mindbody, retries included.</summary>
    public static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(25);

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodyOptions>()
            .Bind(configuration.GetSection(MindbodyOptions.SectionName))
            .Validate(MindbodyOptions.IsValid,
                "Mindbody:ApiKey, Mindbody:SiteId, Mindbody:Username and Mindbody:Password must all be configured, and Mindbody:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton(sp =>
        {
            var monitor = sp.GetRequiredService<IOptionsMonitor<MindbodyOptions>>();
            var settings = monitor.CurrentValue;
            var options = new MindbodyPublicApiClientOptions
            {
                // asked on every request, so a rotated key reaches a running process
                ApiKeyProvider = _ => new ValueTask<string?>(monitor.CurrentValue.ApiKey),
                Timeout = TimeSpan.FromSeconds(8),
                Retry = new RetryOptions { MaxRetries = 2 },
            };
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Production.BaseUrl = settings.BaseUrl;
            }

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddScoped<StudioReadService>();
        services.AddScoped<StudioBookingService>();
        return services;
    }

    /// <summary>Runs <paramref name="work"/> inside the request budget; running out of it is a 4xx, not a crash.</summary>
    public static async Task<T> WithBudgetAsync<T>(CancellationToken requestAborted, Func<CancellationToken, Task<T>> work)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        cts.CancelAfter(RequestBudget);
        try
        {
            return await work(cts.Token);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new StudioException(424, "The studio did not answer in time.") { OutcomeUnknown = true };
        }
    }
}
