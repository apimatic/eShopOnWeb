using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Timeout;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioSettings>(configuration.GetSection(MaxioSettings.SectionName));
        services.AddMemoryCache();

        var client = services.AddHttpClient<IBillingGateway, MaxioBillingGateway>();
        client.RedactLoggedHeaders(new[] { "Authorization" });
        client.AddResilienceHandler("maxio", pipeline => pipeline
            .AddTimeout(TimeSpan.FromSeconds(45))
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromMilliseconds(300),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = args => ValueTask.FromResult(ShouldRetry(args.Context.GetRequestMessage(), args.Outcome))
            })
            .AddTimeout(TimeSpan.FromSeconds(20)));

        return services;
    }

    // A throttled request was not processed, so any method can be repeated. For other failures only reads are
    // retried: a failed write may have taken effect, which SubscriptionService resolves by reference.
    private static bool ShouldRetry(HttpRequestMessage? request, Outcome<HttpResponseMessage> outcome)
    {
        if (outcome.Result?.StatusCode == HttpStatusCode.TooManyRequests)
        {
            return true;
        }

        return request?.Method == HttpMethod.Get
            && (outcome.Exception is HttpRequestException or TimeoutRejectedException
                || outcome.Result?.StatusCode is HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError);
    }
}
