using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceExtensions
{
    /// <summary>
    /// Registers the Mindbody client and the studio services. The settings come from the <c>Mindbody:</c> section and the host
    /// refuses to start when one is missing or blank.
    /// </summary>
    public static IServiceCollection AddMindbodyStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.TryAddSingleton(TimeProvider.System);

        // One long-lived client. Registered before AddMindbodyPublicApiClient so that it (TryAddSingleton) is the one used,
        // built from the SDK's own named HttpClient.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MindbodySettings>>().Value;
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = s.ApiKey,
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                // Per attempt; the caller's overall budget is enforced by the request's cancellation token.
                Timeout = TimeSpan.FromSeconds(6),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    RedactedKeys = new LoggingOptions().RedactedKeys
                        .Concat(["Password", "AccessToken", "BirthDate", "AddressLine1", "MobilePhone", "Email", "PostalCode"]).ToArray(),
                    RedactedHeaders = ["Authorization", "API-Key"],
                },
            };
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Default.Production.BaseUrl = s.BaseUrl!; // verbatim
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MindbodyPublicApi.ServiceCollectionExtensions.HttpClientName);
            return new MindbodyPublicApiClient(http, options);
        });
        services.AddMindbodyPublicApiClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddMemoryCache();
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<StudioSiteContext>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioBookingService>();
        services.AddHostedService<StudioSettleService>();
        return services;
    }

    private sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
    {
        public ValidateOptionsResult Validate(string? name, MindbodySettings options)
        {
            var problems = MindbodySettings.Validate(options);
            return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
        }
    }
}

/// <summary>Settles bookings and clients whose Mindbody write had an unknown outcome, for as long as the process runs.</summary>
public class StudioSettleService : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<StudioSettleService> _logger;

    public StudioSettleService(IServiceScopeFactory scopes, ILogger<StudioSettleService> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(2));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    using var scope = _scopes.CreateScope();
                    // The tables may not exist yet while the database is being created/migrated at startup.
                    await scope.ServiceProvider.GetRequiredService<StudioBookingService>().SweepAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Studio settle pass failed; it will run again");
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}
