using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Core.Hooks;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MaxioClientServices = MaxioAdvancedBilling.ServiceCollectionExtensions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class MaxioSettings
{
    public string ApiKey { get; init; } = string.Empty;
    public string Subdomain { get; init; } = string.Empty;
    public string ProductFamilyHandle { get; init; } = string.Empty;
    public string? BaseUrl { get; init; }
    internal bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}

internal static class MaxioConfiguration
{
    private static MaxioSettings ReadSettings(IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection("Maxio");
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        if (section.Exists())
        {
            Require(settings.ApiKey, "Maxio:ApiKey");
            Require(settings.Subdomain, "Maxio:Subdomain");
            Require(settings.ProductFamilyHandle, "Maxio:ProductFamilyHandle");
            if (settings.BaseUrl is not null)
            {
                if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("http" or "https") || string.IsNullOrEmpty(uri.Host) ||
                    !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) ||
                    !string.IsNullOrEmpty(uri.Fragment))
                {
                    throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) API base address.");
                }
            }
            else if (!Regex.IsMatch(settings.Subdomain, "^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$"))
            {
                throw new InvalidOperationException("Maxio:Subdomain must be a valid DNS label.");
            }

            // The reference application's published sample key cannot protect a deployed billing account.
            if (!environment.IsDevelopment() &&
                (configuration["Jwt:SigningKey"] == AuthorizationConstants.JWT_SECRET_KEY ||
                 string.IsNullOrWhiteSpace(configuration["Jwt:SigningKey"]) ||
                 IdentityTokenClaimService.GetSigningKey(configuration).Length < 32))
            {
                throw new InvalidOperationException("Jwt:SigningKey must be set to a distinct secret of at least 32 bytes when billing is configured outside Development.");
            }
        }

        return settings;
    }

    internal static void AddSubscriptionBilling(this IServiceCollection services)
    {
        services.AddSingleton(provider => ReadSettings(provider.GetRequiredService<IConfiguration>(),
            provider.GetRequiredService<IHostEnvironment>()));
        services.AddHttpClient(MaxioClientServices.HttpClientName,
                client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .SetHandlerLifetime(Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(provider =>
        {
            var settings = provider.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(4),
                Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) },
                Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
            };
            if (settings.IsConfigured)
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
                options.Server.Production.Us.Site = settings.Subdomain;
                if (settings.BaseUrl is not null)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
            }

            var logger = provider.GetRequiredService<ILogger<SubscriptionBilling>>();
            options.Hooks =
            [
                SdkHook.OnResponse((response, context) => logger.LogDebug(
                    "Maxio {Method} {Path} returned {StatusCode}",
                    context.Method, context.Uri.AbsolutePath, (int)response.StatusCode))
            ];
            var httpClient = provider.GetRequiredService<IHttpClientFactory>()
                .CreateClient(MaxioClientServices.HttpClientName);
            return new MaxioAdvancedBillingClient(httpClient, options);
        });
        services.AddScoped<BillingWriteClaims>();
        services.AddScoped<SubscriptionBilling>();
    }

    private static void Require(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{key} must be configured.");
        }
    }
}
