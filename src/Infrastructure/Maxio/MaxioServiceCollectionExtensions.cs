using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ISubscriptionService"/> backed by Maxio Advanced Billing.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>().Bind(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddTransient<MaxioRetryHandler>();
        services.AddHttpClient<MaxioClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                client.BaseAddress = options.GetBaseAddress();
                client.Timeout = TimeSpan.FromSeconds(30);

                // Per the spec's BasicAuth scheme: the API key is the user name, the password is a literal "x".
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .RemoveAllLoggers() // They would log full URLs and headers; MaxioClient logs what is safe to.
            .AddHttpMessageHandler<MaxioRetryHandler>();

        services.AddSingleton<SubscriberLock>();
        services.AddScoped<ISubscriptionService, MaxioSubscriptionService>();

        return services;
    }
}
