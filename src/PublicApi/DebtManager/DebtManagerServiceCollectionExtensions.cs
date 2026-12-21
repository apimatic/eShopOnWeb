using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SpinwheelApi;
using SpinwheelApi.Core.Configuration;
using SpinwheelApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.DebtManager;

public static class DebtManagerServiceCollectionExtensions
{
    public const string SectionName = "Spinwheel";
    public const string ApiKeyKey = SectionName + ":ApiKey";
    public const string BaseUrlKey = SectionName + ":BaseUrl";
    public const string SecureBaseUrlKey = SectionName + ":SecureBaseUrl";

    /// <summary>Per-attempt bound on a Spinwheel call; the gateway bounds each whole call.</summary>
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Registers the debt manager and its Spinwheel client. Throws when <c>Spinwheel:ApiKey</c> is missing,
    /// so the host refuses to start instead of failing a shopper's first request.
    /// </summary>
    public static IServiceCollection AddDebtManager(this IServiceCollection services, IConfiguration configuration)
    {
        if (string.IsNullOrWhiteSpace(configuration[ApiKeyKey]))
        {
            throw new InvalidOperationException(
                $"{ApiKeyKey} is not configured. Set it through user-secrets, the environment variable "
                + "Spinwheel__ApiKey or your secret store before starting the app.");
        }
        var baseUrl = OptionalUrl(configuration, BaseUrlKey);
        var secureBaseUrl = OptionalUrl(configuration, SecureBaseUrlKey);

        services.AddSpinwheelApiClient(options =>
            {
                options.Environment = ServerEnvironment.Sandbox;
                if (baseUrl is not null) options.Server.Default.Sandbox.BaseUrl = baseUrl;
                if (secureBaseUrl is not null) options.Server.Secure.Sandbox.BaseUrl = secureBaseUrl;

                // Asked on every request, so a rotated key is picked up from configuration without a restart.
                options.BearerAuthProvider = _ => new ValueTask<string?>(
                    string.IsNullOrWhiteSpace(configuration[ApiKeyKey]) ? null : configuration[ApiKeyKey]);

                options.Timeout = AttemptTimeout;
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Request bodies carry account numbers, card expiries and addresses: never log them.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            // The SDK client is a singleton that lives for weeks: recycle pooled connections so DNS changes
            // at Spinwheel are picked up.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<KeyedLocks>();
        services.AddSingleton<SpinwheelGateway>();
        services.AddScoped<DebtManagerService>();
        return services;
    }

    private static string? OptionalUrl(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{key} must be an absolute URL when it is set.");
        }
        return value; // used verbatim
    }
}
