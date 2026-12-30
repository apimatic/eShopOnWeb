using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }
}

internal static class MaxioBillingConfiguration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>();
        if (settings is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        }

        if (string.IsNullOrEmpty(settings.BaseUrl))
        {
            if (settings.Subdomain is null ||
                !Regex.IsMatch(settings.Subdomain, @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                throw new InvalidOperationException("Maxio:Subdomain must be a valid subdomain label.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var baseUrl) ||
                 (baseUrl.Scheme != Uri.UriSchemeHttps && baseUrl.Scheme != Uri.UriSchemeHttp) ||
                 baseUrl.UserInfo.Length != 0 || baseUrl.Query.Length != 0 || baseUrl.Fragment.Length != 0)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) base URL.");
        }

        services.AddSingleton(settings);
        services.AddScoped<BillingClaims>();
        services.AddScoped(provider => new SubscriptionBilling(
            provider.GetRequiredService<MaxioAdvancedBillingClient>(),
            provider.GetRequiredService<BillingClaims>(),
            settings,
            provider.GetRequiredService<IHostEnvironment>(),
            provider.GetRequiredService<ILogger<SubscriptionBilling>>()));
        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
                options.Environment = ServerEnvironment.Us;
                if (!string.IsNullOrEmpty(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }

                options.Timeout = TimeSpan.FromSeconds(3);
                options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) };
                options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AllowAutoRedirect = false,
                UseCookies = false
            })
            .RemoveAllLoggers();
    }
}
