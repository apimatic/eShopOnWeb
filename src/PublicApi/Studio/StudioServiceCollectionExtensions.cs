using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the studio integration. The Mindbody settings are read from the <c>Mindbody:</c> section
    /// when the host starts, and the host refuses to start when one is missing or blank.
    /// </summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);

        // Built once, when first needed: a rotated secret takes effect when the process restarts.
        services.AddSingleton(_ => MindbodySettings.Load(configuration));

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<MindbodySettings>();
            var options = new MindbodyPublicApiClientOptions
            {
                ApiKey = settings.ApiKey,
                // one attempt may take 6 s; the whole request is bounded by StudioHttp.Budget
                Timeout = TimeSpan.FromSeconds(6),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                // assigned explicitly so MINDBODY_PUBLIC_API_LOG cannot switch body logging on; bodies carry personal data
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            if (settings.EffectiveBaseUrl is { } baseUrl)
                options.Server.Default.Production.BaseUrl = baseUrl; // used verbatim

            // The client lives for the whole process: recycle pooled connections so DNS changes are picked up.
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            return new MindbodyPublicApiClient(http, options);
        });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();

        var inMemoryName = "Studio-" + Guid.NewGuid().ToString("N"); // one store per host
        services.AddDbContext<StudioContext>(o =>
        {
            if (bool.TryParse(configuration["UseOnlyInMemoryDatabase"], out var inMemory) && inMemory)
                o.UseInMemoryDatabase(inMemoryName);
            else
                o.UseSqlServer(configuration.GetConnectionString("CatalogConnection"));
        });
        services.AddScoped<StudioStore>();
        services.AddScoped<StudioClientService>();
        services.AddScoped<StudioCatalogService>();
        services.AddScoped<StudioBookingService>();
        services.AddScoped<StudioServices>();

        services.AddHostedService<StudioStartup>();
        return services;
    }

    private sealed class StudioStartup : IHostedService
    {
        private readonly IServiceProvider _services;

        public StudioStartup(IServiceProvider services) => _services = services;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // throws (and so stops the host) when a Mindbody setting is missing or blank
            _ = _services.GetRequiredService<MindbodySettings>();
            using var scope = _services.CreateScope();
            scope.ServiceProvider.GetRequiredService<StudioContext>().EnsureStudioTables();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
