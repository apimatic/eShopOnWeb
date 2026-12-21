using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SpinwheelApi;
using SpinwheelApi.Core.Configuration;
using SpinwheelApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Registers the Spinwheel SDK client and the debt manager services.
/// Settings come from the <c>Spinwheel:</c> configuration section:
/// <c>Spinwheel:ApiKey</c> (required), <c>Spinwheel:BaseUrl</c> and <c>Spinwheel:SecureBaseUrl</c> (optional overrides
/// of the sandbox addresses, used verbatim when set).
/// </summary>
public static class SpinwheelRegistration
{
    public const string SectionName = "Spinwheel";
    public const string ApiKeyKey = SectionName + ":ApiKey";
    public const string BaseUrlKey = SectionName + ":BaseUrl";
    public const string SecureBaseUrlKey = SectionName + ":SecureBaseUrl";

    /// <summary>Per-attempt bound on one HTTP exchange with Spinwheel.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddSpinwheelDebtManager(this IServiceCollection services, IConfiguration configuration)
    {
        // Fail fast: refuse to start without a key rather than failing on a shopper's first request.
        // The value itself is never logged or echoed.
        if (string.IsNullOrWhiteSpace(configuration[ApiKeyKey]))
        {
            throw new InvalidOperationException(
                $"{ApiKeyKey} is not configured. Set it with .NET user-secrets, an environment variable " +
                "(Spinwheel__ApiKey) or the deployment's secret store before starting the app.");
        }

        var baseUrl = OptionalUrl(configuration, BaseUrlKey);
        var secureBaseUrl = OptionalUrl(configuration, SecureBaseUrlKey);

        services.AddSpinwheelApiClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                if (baseUrl is not null)
                {
                    options.Server.Default.Sandbox.BaseUrl = baseUrl;
                }
                if (secureBaseUrl is not null)
                {
                    options.Server.Secure.Sandbox.BaseUrl = secureBaseUrl;
                }

                // Asked on every request, so a rotated key (user-secrets / appsettings reload) takes effect
                // without restarting a process that runs for weeks. Never falls back to the SDK's own
                // environment variable: a key that goes blank fails the call instead.
                options.BearerAuthProvider = _ =>
                {
                    var key = configuration[ApiKeyKey];
                    return new ValueTask<string?>(string.IsNullOrWhiteSpace(key) ? null : key.Trim());
                };

                options.Timeout = AttemptTimeout;

                // Account numbers, card expiry dates and billing addresses travel in request bodies, and the
                // full card number comes back from UpdateCreditCard: bodies and headers are never logged.
                // LoggerFactory is filled from the container by AddSpinwheelApiClient, which also keeps the
                // SPINWHEEL_API_LOG variable from switching body logging on.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            // The SDK client is a singleton for the life of the process: recycle pooled connections so DNS
            // changes on Spinwheel's side are picked up without a restart.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<KeyedLock>();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<SpinwheelGateway>();
        services.AddScoped<DebtLinkStore>();
        services.AddScoped<DebtManager>();
        return services;
    }

    private static string? OptionalUrl(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException($"{key} must be an absolute http(s) URL when it is set.");
        }

        return value;
    }
}
