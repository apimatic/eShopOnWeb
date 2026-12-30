using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }

    internal string SiteIdentity => BaseUrl is null
        ? Subdomain!.ToLowerInvariant()
        : new Uri(BaseUrl).AbsoluteUri.TrimEnd('/');
}

internal static class MaxioBillingRegistration
{
    internal const string HttpClientName = nameof(MaxioAdvancedBillingClient);

    public static bool AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>();
        services.AddScoped<SubscriptionBilling>();
        if (settings is null)
        {
            services.AddSingleton(new MaxioSettings());
            return false;
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey) || string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Configure Maxio:ApiKey and Maxio:ProductFamilyHandle.");
        }

        if (settings.BaseUrl is null)
        {
            if (settings.Subdomain is not { Length: > 0 } subdomain
                || subdomain.Contains('.') || Uri.CheckHostName(subdomain) != UriHostNameType.Dns)
            {
                throw new InvalidOperationException("Configure Maxio:Subdomain with the site's subdomain.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.UserInfo.Length + uri.Query.Length + uri.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Configure Maxio:BaseUrl with an absolute HTTP or HTTPS base address.");
        }

        services.AddSingleton(settings);
        services.AddHttpClient(HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton(provider =>
        {
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" },
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(200) },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false }
            };

            if (settings.BaseUrl is { } baseUrl)
            {
                options.Server.Production.Us.BaseUrl = baseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
            }

            var httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });
        return true;
    }
}
