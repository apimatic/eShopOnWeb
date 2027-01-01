using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Requests.ProductFamilies;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Deployments that only export the MAXIO_* variables keep working: each one fills its "Maxio:" key
    /// when (and only when) that key is blank everywhere else (user-secrets, appsettings, Maxio__* variables).
    /// </summary>
    public static void AddMaxioEnvironmentFallback(this IConfigurationManager configuration)
    {
        void Fill(string key, string variable)
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
            {
                var value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value)) configuration[key] = value;
            }
        }

        Fill($"{MaxioSettings.SectionName}:ApiKey", "MAXIO_API_KEY");
        Fill($"{MaxioSettings.SectionName}:Subdomain", "MAXIO_SITE_SUBDOMAIN");
        Fill($"{MaxioSettings.SectionName}:ProductFamilyHandle", "MAXIO_DEFAULT_PRODUCT_FAMILY");
        Fill($"{MaxioSettings.SectionName}:Environment", "MAXIO_ENVIRONMENT");
    }

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured (set it via user-secrets or your secret store).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl, when set, must be an absolute URL.")
            .Validate(s => s.AttemptTimeoutSeconds > 0 && s.RequestBudgetSeconds > 0, "Maxio timeouts must be positive.")
            .ValidateOnStart();

        // Registered before the SDK helper so this factory (which reads the validated settings) wins its TryAddSingleton.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = settings.UseEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds),
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            };
            if (settings.UseEu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddMaxioAdvancedBillingClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();
        services.AddHostedService<MaxioStartupCheck>();
        return services;
    }
}

/// <summary>Refuses to start the host when the credentials or the configured product family do not check out.</summary>
public sealed class MaxioStartupCheck : IHostedService
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioSettings _settings;
    private readonly ILogger<MaxioStartupCheck> _logger;

    public MaxioStartupCheck(MaxioAdvancedBillingClient client, IOptions<MaxioSettings> settings, ILogger<MaxioStartupCheck> logger)
    {
        _client = client;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_settings.VerifyOnStart) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_settings.RequestBudgetSeconds));
        try
        {
            var families = await _client.ProductFamilies.ListProductFamilies(new ListProductFamiliesRequest(), cancellationToken: cts.Token);
            if (!families.Any(f => f.ProductFamily?.Handle == _settings.ProductFamilyHandle))
                throw new InvalidOperationException(
                    "Maxio:ProductFamilyHandle does not match any product family on the configured Maxio site.");
            _logger.LogInformation("Maxio reachable; product family '{Handle}' found", _settings.ProductFamilyHandle);
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Could not verify the Maxio configuration at startup (check Maxio:ApiKey, Maxio:Subdomain, Maxio:BaseUrl and connectivity): " + ex.GetType().Name, ex);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
