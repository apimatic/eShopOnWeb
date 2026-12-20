using System;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    private static readonly Regex SubdomainPattern = new(
        "^[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?$",
        RegexOptions.Compiled);

    /// <summary>
    /// Registers Maxio settings, HTTP client and subscription use cases.
    /// Configuration is validated lazily (when a Maxio endpoint is used) so
    /// the rest of the API still starts on machines without billing secrets.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddHttpClient<IMaxioBillingClient, MaxioBillingClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            ValidateOptions(options);

            var baseAddress = new Uri(BuildBaseUrl(options), UriKind.Absolute);
            client.BaseAddress = baseAddress;
            client.Timeout = TimeSpan.FromSeconds(30);
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:X"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }

    internal static string BuildBaseUrl(MaxioOptions options)
    {
        ValidateOptions(options);
        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            return options.BaseUrl!;
        }

        return $"https://{options.Subdomain}.chargify.com/";
    }

    internal static void ValidateOptions(MaxioOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException(
                "Maxio is not configured: set Maxio:ApiKey from MAXIO_API_KEY.");
        }

        if (string.IsNullOrWhiteSpace(options.ProductFamilyHandle))
        {
            throw new MaxioConfigurationException(
                "Maxio is not configured: set Maxio:ProductFamilyHandle from MAXIO_DEFAULT_PRODUCT_FAMILY.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new MaxioConfigurationException("Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(options.Subdomain) || !SubdomainPattern.IsMatch(options.Subdomain!))
        {
            throw new MaxioConfigurationException(
                "Maxio is not configured: set Maxio:Subdomain from MAXIO_SITE_SUBDOMAIN, or set Maxio:BaseUrl.");
        }
    }
}
