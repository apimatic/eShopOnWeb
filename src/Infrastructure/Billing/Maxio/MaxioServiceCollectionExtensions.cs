using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers subscription billing backed by Maxio. Missing settings do not stop the application:
    /// the rest of the shop keeps working and the subscription endpoints report the problem.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));

        services.AddSingleton<SubscriberLocks>();
        services.AddSingleton<MaxioConcurrencyGate>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (options.MissingSettings().Length > 0) return;

                client.BaseAddress = options.ResolveBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds));
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                // HTTP Basic: the API key is the user name and the password is a literal "X".
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey!.Trim()}:X")));
            })
            // The default request logging prints full URLs, which would include user references.
            .RemoveAllLoggers()
            .AddHttpMessageHandler(() => new MaxioReadRetryHandler())
            .AddHttpMessageHandler(provider =>
                new MaxioConcurrencyHandler(provider.GetRequiredService<MaxioConcurrencyGate>()));

        return services;
    }
}
