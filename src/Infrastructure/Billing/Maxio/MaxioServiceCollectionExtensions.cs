using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio Advanced Billing as the application's <see cref="IBillingGateway"/>,
    /// configured from the <c>Maxio</c> configuration section.
    /// </summary>
    /// <remarks>
    /// The settings are validated when they are first used rather than at startup, so a
    /// deployment that has not configured Maxio still serves everything else; the
    /// subscription endpoints then answer 503 naming the missing keys.
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddMemoryCache();
        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<IMaxioClient, MaxioClient>(MaxioClient.HttpClientName, httpClient =>
            {
                // Each attempt is bounded by MaxioRetryHandler (Maxio:TimeoutSeconds).
                httpClient.Timeout = Timeout.InfiniteTimeSpan;
                httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("eShopOnWeb-PublicApi");
            })
            // The factory's default loggers write full request URIs, whose query strings carry
            // shopper identifiers. MaxioClient logs operation, status and duration instead.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        services.AddScoped<IBillingGateway, MaxioBillingGateway>();
        return services;
    }
}
