using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }

    public static bool AddBilling(IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection("Maxio");
        var settings = section.Get<MaxioSettings>();
        if (settings is null)
        {
            return false;
        }

        var apiKey = Require(settings.ApiKey, "Maxio:ApiKey");
        Require(settings.ProductFamilyHandle, "Maxio:ProductFamilyHandle");
        if (settings.BaseUrl is null)
        {
            var subdomain = Require(settings.Subdomain, "Maxio:Subdomain");
            if (Uri.CheckHostName(subdomain) != UriHostNameType.Dns || subdomain.Contains('.'))
            {
                throw new InvalidOperationException("Maxio:Subdomain must be a single DNS label.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS base address.");
        }

        services.AddSingleton(settings);
        services.AddScoped<SubscriptionBilling>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain ?? string.Empty;
            if (settings.BaseUrl is not null)
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        .RemoveAllLoggers();

        return true;
    }

    private static string Require(string? value, string key) => string.IsNullOrWhiteSpace(value)
        ? throw new InvalidOperationException($"{key} is required for subscription billing.")
        : value;
}
