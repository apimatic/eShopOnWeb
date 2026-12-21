using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpinwheelApi;
using SpinwheelApi.Core.Configuration;
using SpinwheelApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

public static class SpinwheelServiceCollectionExtensions
{
    /// <summary>Per-attempt bound on one Spinwheel HTTP attempt.</summary>
    internal static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers the Spinwheel SDK client and the debt manager. The host refuses to start when
    /// <c>Spinwheel:ApiKey</c> is missing or blank, instead of failing the first shopper request.
    /// </summary>
    public static IServiceCollection AddSpinwheelDebtManager(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SpinwheelSettings>()
            .Bind(configuration.GetSection(SpinwheelSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Spinwheel:ApiKey is not configured. Set it with .NET user-secrets, an environment variable or the deployment's secret store.")
            .Validate(s => IsAbsoluteUrlOrEmpty(s.BaseUrl), "Spinwheel:BaseUrl must be an absolute URL when set.")
            .Validate(s => IsAbsoluteUrlOrEmpty(s.SecureBaseUrl), "Spinwheel:SecureBaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // Our own registration of the client wins over the SDK's TryAdd; it is built from the SDK's named
        // HttpClient so the transport configured below applies to it. One long-lived client for the process.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<SpinwheelSettings>>().Value;
            var options = new SpinwheelApiClientOptions
            {
                // Set explicitly so the SDK's own environment-variable fallback is never the credential source.
                BearerAuth = settings.ApiKey,
                Environment = ServerEnvironment.Sandbox,
                Timeout = AttemptTimeout,
                // GETs are retried by the SDK; PATCH/POST are not (their repeats are settled by the debt manager).
                Retry = new RetryOptions { MaxRetries = 2 },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                // Request bodies carry account and card numbers: never log them. Setting the factory also
                // disarms the SDK's logging environment variable.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
            }

            if (!string.IsNullOrWhiteSpace(settings.SecureBaseUrl))
            {
                options.Server.Secure.Sandbox.BaseUrl = settings.SecureBaseUrl;
            }

            var httpClient = sp.GetRequiredService<IHttpClientFactory>().CreateClient(SpinwheelApi.ServiceCollectionExtensions.HttpClientName);
            return new SpinwheelApiClient(httpClient, options);
        });

        services.AddSpinwheelApiClient()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client lives for the whole process (weeks): recycle pooled connections so DNS changes are seen.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedTurns>();
        services.AddSingleton<RefreshFlights>();
        services.AddScoped<SpinwheelLinkStore>();
        services.AddScoped<DebtManager>();

        return services;
    }

    private static bool IsAbsoluteUrlOrEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) || Uri.TryCreate(value, UriKind.Absolute, out _);
}
