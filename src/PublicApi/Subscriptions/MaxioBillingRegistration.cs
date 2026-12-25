using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioBillingSettings
{
    public string ApiKey { get; set; } = "";
    public string Subdomain { get; set; } = "";
    public string ProductFamilyHandle { get; set; } = "";
    public string? BaseUrl { get; set; }
}

public static class MaxioBillingRegistration
{
    public const string HttpClientName = "MaxioBilling";

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioBillingSettings>()
            .Bind(configuration.GetSection("Maxio"))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => ValidSubdomain(s.Subdomain), "Maxio:Subdomain must be a valid site label.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(s => ValidBaseUrl(s.BaseUrl), "Maxio:BaseUrl must be an HTTPS URL, or a loopback HTTP URL for tests.")
            .ValidateOnStart();

        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false
            })
            .AddHttpMessageHandler(() => new SingleSendHandler());

        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioBillingSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = RetryOptions.Disabled(),
                Logging = new LoggingOptions
                {
                    LoggerFactory = NullLoggerFactory.Instance,
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedKeys = ["sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password", "refresh_token", "code", "assertion", "client_assertion", "first_name", "last_name", "email", "reference", "customer"]
                }
            };
            options.Server.Production.Us.Site = settings.Subdomain;
            if (settings.BaseUrl is not null)
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            return new MaxioAdvancedBillingClient(sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName), options);
        });
        services.AddSingleton<IMaxioBilling, MaxioBilling>();
        return services;
    }

    private static bool ValidSubdomain(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 63 &&
        value[0] != '-' && value[^1] != '-' &&
        value.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-');

    private static bool ValidBaseUrl(string? value)
    {
        if (value is null) return true;
        if (string.IsNullOrWhiteSpace(value) || value != value.Trim() ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) ||
            value.Contains('{') || value.Contains('}')) return false;
        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }
}

internal sealed class SingleSendHandler : DelegatingHandler
{
    private static readonly AsyncLocal<SendState?> Current = new();

    internal static IDisposable BeginWrite()
    {
        var previous = Current.Value;
        Current.Value = new SendState();
        return new Scope(previous);
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Current.Value is { } state && Interlocked.Exchange(ref state.Sent, 1) != 0)
            throw new DuplicateSendException();
        return base.SendAsync(request, cancellationToken);
    }

    internal sealed class DuplicateSendException : Exception;
    private sealed class SendState { internal int Sent; }
    private sealed class Scope(SendState? previous) : IDisposable
    {
        public void Dispose() => Current.Value = previous;
    }
}
