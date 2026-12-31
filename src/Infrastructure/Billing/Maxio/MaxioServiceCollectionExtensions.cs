using System;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Polly;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.CONFIG_NAME));
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddMemoryCache();

        services.AddHttpClient<ISubscriptionBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var settings = GetSettings(provider);
                client.BaseAddress = GetBaseAddress(settings);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.Timeout = Timeout.InfiniteTimeSpan; // the pipeline below limits the duration
            })
            .RedactLoggedHeaders(new[] { "Authorization" })
            .AddResilienceHandler("maxio", pipeline => pipeline
                .AddTimeout(TimeSpan.FromSeconds(60))
                // Handles 408, 429 (honouring Retry-After), 5xx, timeouts and connection failures. Retrying a POST is
                // safe here because everything created carries a unique reference: a repeat is refused, not duplicated.
                .AddRetry(new HttpRetryStrategyOptions
                {
                    MaxRetryAttempts = 2,
                    Delay = TimeSpan.FromMilliseconds(500),
                    BackoffType = DelayBackoffType.Exponential,
                    UseJitter = true
                })
                .AddTimeout(TimeSpan.FromSeconds(25)));

        return services;
    }

    // Validated on use rather than at startup: the shop's other endpoints work without billing.
    private static MaxioSettings GetSettings(IServiceProvider provider)
    {
        try
        {
            return provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
        }
        catch (OptionsValidationException ex)
        {
            throw new BillingUnavailableException("Maxio billing is not configured", ex);
        }
    }

    private static Uri GetBaseAddress(MaxioSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return new Uri($"https://{settings.Subdomain}.chargify.com/");
        }

        // Without a trailing slash, resolving relative paths would drop the last segment of the configured address.
        return new Uri(settings.BaseUrl.EndsWith('/') ? settings.BaseUrl : settings.BaseUrl + "/");
    }
}
