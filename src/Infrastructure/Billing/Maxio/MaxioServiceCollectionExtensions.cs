using System;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers Maxio as the billing system. Missing settings do not stop the host from starting; the
    /// billing operations report them when used, so the rest of the application keeps working.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddSingleton<MaxioConcurrencyLimiter>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
                if (!options.IsConfigured) return;

                client.BaseAddress = options.ResolveBaseAddress();
                // The API key is the user name; the password is ignored.
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey!.Trim()}:X")));
                client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .AddHttpMessageHandler(provider =>
                new MaxioConcurrencyHandler(provider.GetRequiredService<MaxioConcurrencyLimiter>()))
            .RedactLoggedHeaders(new[] { "Authorization" });

        return services;
    }
}
