using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu
        : string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Us
        : throw new InvalidOperationException("Maxio:Environment must be US or EU.");

    /// <summary>Fails fast at startup when a required setting is missing or blank.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException("Configuration value Maxio:ApiKey is missing.");
        if (string.IsNullOrWhiteSpace(Subdomain)) throw new InvalidOperationException("Configuration value Maxio:Subdomain is missing.");
        ParseEnvironment();
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddSingleton(settings);
        services.AddSingleton<MaxioAdvancedBillingClient>(sp =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = settings.ParseEnvironment(),
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(30),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() },
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Optional override: used verbatim as the API base address.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }

            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddSingleton<ClaimService>();
        services.AddScoped<BillingService>();
        return services;
    }
}

/// <summary>An error the app answers with a 4xx/5xx and a reason.</summary>
public class BillingException : Exception
{
    public int StatusCode { get; }
    public BillingException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>Claims made before a write so a concurrent duplicate is refused before reaching Maxio.</summary>
public class ClaimService
{
    private readonly ConcurrentDictionary<string, DateTime> _claims = new();
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(5);

    public IDisposable Claim(string key)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            if (_claims.TryAdd(key, now)) return new Releaser(this, key);
            if (_claims.TryGetValue(key, out var at) && now - at > Stale)
            {
                if (_claims.TryUpdate(key, now, at)) return new Releaser(this, key);
                continue;
            }
            throw new BillingException(409, "An identical request is already in progress.");
        }
    }

    private sealed class Releaser(ClaimService owner, string key) : IDisposable
    {
        public void Dispose() => owner._claims.TryRemove(key, out _);
    }
}

public static class MaxioCall
{
    /// <summary>Runs an SDK call; translates every SDK failure into a BillingException.
    /// <paramref name="typedMessage"/> reads the typed error body for Case A operations.</summary>
    public static async Task<T> Run<T>(Func<Task<T>> call, ILogger logger, Func<ApiException, string?>? typedMessage = null)
    {
        try
        {
            return await call();
        }
        catch (ApiException ex)
        {
            var status = (int)ex.StatusCode;
            var detail = typedMessage?.Invoke(ex);
            if (detail is null && ex is ApiException<RawError> raw)
            {
                try { detail = raw.Error.ReadAsString(); } catch { }
            }
            logger.LogWarning("Maxio answered {Status} for {Call}: {Detail}", status, ex.Method, detail);
            if (ex is ResponseDeserializationException && status is >= 200 and < 300)
                throw new BillingException(502, "Maxio returned a response that could not be processed.", ex);
            var reason = string.IsNullOrWhiteSpace(detail) ? $"Maxio refused the request (HTTP {status})." : $"Maxio refused the request: {Trim(detail)}";
            if (status is 401 or 403) throw new BillingException(502, "Billing system credentials were rejected.", ex);
            if (status == 429) throw new BillingException(503, "Billing system is busy, try again shortly.", ex);
            if (status == 404) throw new BillingException(404, reason, ex);
            if (status is >= 400 and < 500) throw new BillingException(status == 422 ? 422 : 400, reason, ex);
            throw new BillingException(502, "Billing system error.", ex);
        }
        catch (SdkTimeoutException ex)
        {
            logger.LogError(ex, "Maxio timed out");
            throw new BillingException(504, "Billing system did not answer in time; the outcome is unknown.", ex);
        }
        catch (SdkConnectionException ex)
        {
            logger.LogError(ex, "Maxio unreachable");
            throw new BillingException(502, "Billing system unreachable; the outcome is unknown.", ex);
        }
        catch (AuthSchemeException ex)
        {
            logger.LogError(ex, "Maxio credentials unusable");
            throw new BillingException(502, "Billing system credentials are not usable.", ex);
        }
    }

    public static string? ErrorList(MaxioAdvancedBilling.Models.ErrorListResponse1? body) =>
        body is null ? null : string.Join("; ", body.Errors);

    private static string Trim(string s) => s.Length > 400 ? s[..400] : s;
}
