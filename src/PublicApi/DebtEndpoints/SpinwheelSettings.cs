using System;
using System.Net.Http;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpinwheelApi;
using SpinwheelApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// The <c>Spinwheel:</c> configuration section.
/// </summary>
public class SpinwheelSettings
{
    public const string CONFIG_NAME = "Spinwheel";

    /// <summary>Spinwheel secret key (bearer token). Required.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional override of the sandbox address of the standard Spinwheel host.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional override of the sandbox address of the secure Spinwheel host.</summary>
    public string? SecureBaseUrl { get; set; }
}

public static class SpinwheelServiceCollectionExtensions
{
    private const string HTTP_CLIENT_NAME = "Spinwheel";

    /// <summary>
    /// Binds <c>Spinwheel:</c> settings (refusing to start when the key is missing), registers
    /// the single long-lived Spinwheel SDK client and the debt services.
    /// </summary>
    public static IServiceCollection AddSpinwheelDebts(this IServiceCollection services)
    {
        services.AddOptions<SpinwheelSettings>()
            .BindConfiguration(SpinwheelSettings.CONFIG_NAME)
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey),
                "Spinwheel:ApiKey is not configured. Set it with user-secrets or the Spinwheel__ApiKey environment variable.")
            .Validate(s => IsValidOptionalUrl(s.BaseUrl), "Spinwheel:BaseUrl must be an absolute http(s) URL when set.")
            .Validate(s => IsValidOptionalUrl(s.SecureBaseUrl), "Spinwheel:SecureBaseUrl must be an absolute http(s) URL when set.")
            .ValidateOnStart();

        services.AddHttpClient(HTTP_CLIENT_NAME, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // the client is a singleton for weeks: recycle connections so DNS changes are picked up
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<SpinwheelSettings>>().Value;
            var options = new SpinwheelApiClientOptions
            {
                BearerAuth = settings.ApiKey,
                Timeout = TimeSpan.FromSeconds(10), // per attempt
                Retry = new RetryOptions { MaxRetries = 2 },
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System,
                // Request bodies carry account numbers: never log them.
                Logging = new LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            // Environment stays Sandbox (the SDK default); overrides replace the sandbox addresses verbatim.
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Default.Sandbox.BaseUrl = settings.BaseUrl;
            if (!string.IsNullOrWhiteSpace(settings.SecureBaseUrl))
                options.Server.Secure.Sandbox.BaseUrl = settings.SecureBaseUrl;

            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HTTP_CLIENT_NAME);
            return new SpinwheelApiClient(http, options);
        });

        services.AddSingleton<SpinwheelDebtService>();
        services.AddScoped<DebtLinkStore>();
        return services;
    }

    private static bool IsValidOptionalUrl(string? url) =>
        string.IsNullOrWhiteSpace(url)
        || (Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps));
}
