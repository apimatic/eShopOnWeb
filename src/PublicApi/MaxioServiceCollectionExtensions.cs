using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi;

public static class MaxioServiceCollectionExtensions
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private static string FirstNonEmpty(string? configuredValue, string? environmentValue) =>
        !string.IsNullOrWhiteSpace(configuredValue) ? configuredValue : environmentValue ?? string.Empty;

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();

        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .PostConfigure<IConfiguration>((options, currentConfiguration) =>
            {
                // The sandbox credentials are supplied as MAXIO_* environment
                // variables. User-secrets (bound above) are the primary source;
                // fall back to the environment names for non-development hosts.
                options.ApiKey = FirstNonEmpty(currentConfiguration["Maxio:ApiKey"], Environment.GetEnvironmentVariable("MAXIO_API_KEY"));
                options.Subdomain = FirstNonEmpty(currentConfiguration["Maxio:Subdomain"], Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));
                options.ProductFamilyHandle = FirstNonEmpty(currentConfiguration["Maxio:ProductFamilyHandle"], Environment.GetEnvironmentVariable("MAXIO_DEFAULT_PRODUCT_FAMILY"));
            })
            .ValidateDataAnnotations()
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), "Maxio:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.Subdomain), "Maxio:Subdomain is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(o =>
            {
                try
                {
                    _ = o.ResolveBaseAddress();
                    return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
                {
                    return false;
                }
            }, "Maxio:BaseUrl must be an absolute HTTP(S) URL when set.")
            .ValidateOnStart();

        services.AddTransient<MaxioTransientRetryHandler>();

        services.AddHttpClient<IMaxioApiClient, MaxioApiClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;

            client.BaseAddress = options.ResolveBaseAddress();
            client.Timeout = RequestTimeout;
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("eShopOnWeb-PublicApi", "1.0"));

            // Advanced Billing authenticates with the API key as the Basic user name
            // and "x" as the password. The value is never logged.
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        })
        .AddHttpMessageHandler<MaxioTransientRetryHandler>();

        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();

        return services;
    }
}