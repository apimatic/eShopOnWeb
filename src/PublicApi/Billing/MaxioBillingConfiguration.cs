using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public sealed record MaxioBillingSite(string ProductFamilyHandle, string ClaimScope);

internal static class MaxioBillingConfiguration
{
    public static void AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<MaxioBillingService>();

        var section = configuration.GetSection("Maxio");
        if (!section.Exists())
        {
            return;
        }

        var apiKey = Required(section, "ApiKey");
        var subdomain = Required(section, "Subdomain");
        var familyHandle = Required(section, "ProductFamilyHandle");
        var baseUrl = section["BaseUrl"];
        if (baseUrl is not null && (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(address.UserInfo)
            || !string.IsNullOrEmpty(address.Query)
            || !string.IsNullOrEmpty(address.Fragment)))
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) base address.");
        }

        if (baseUrl is null && Uri.CheckHostName(subdomain + ".example") != UriHostNameType.Dns)
        {
            throw new InvalidOperationException("Maxio:Subdomain must be a DNS subdomain.");
        }

        var environment = configuration["MAXIO_ENVIRONMENT"]?.ToUpperInvariant() switch
        {
            "EU" => ServerEnvironment.Eu,
            "US" or "SANDBOX" or "" or null => ServerEnvironment.Us,
            _ => throw new InvalidOperationException("MAXIO_ENVIRONMENT must identify US or EU hosting.")
        };

        var claimScope = baseUrl ?? $"{environment}/{subdomain.ToLowerInvariant()}";
        services.AddSingleton(new MaxioBillingSite(familyHandle, claimScope));
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = environment;
            options.BasicAuth = new BasicAuthCredentials { Username = apiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(4);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) };
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance };

            if (environment == ServerEnvironment.Eu)
            {
                options.Server.Production.Eu.Site = subdomain;
                if (baseUrl is not null)
                {
                    options.Server.Production.Eu.BaseUrl = baseUrl;
                }
            }
            else
            {
                options.Server.Production.Us.Site = subdomain;
                if (baseUrl is not null)
                {
                    options.Server.Production.Us.BaseUrl = baseUrl;
                }
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            UseCookies = false
        });
    }

    private static string Required(IConfigurationSection section, string key) =>
        section[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Configure Maxio:{key} before enabling billing.");
}
