using System;
using System.Net.Http;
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
    /// Registers Maxio as the billing system. Settings are validated on first use rather than at startup, so
    /// that the rest of the shop keeps running on environments without billing.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMemoryCache();
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection(MaxioSettings.CONFIG_NAME));
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddTransient<MaxioRetryHandler>();

        services.AddHttpClient<IBillingGateway, MaxioBillingGateway>((provider, http) =>
            {
                var settings = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
                http.BaseAddress = settings.GetBaseAddress();
                http.Timeout = TimeSpan.FromSeconds(30);

                // BasicAuth scheme from the specification: the API key is the user name, the password is "x".
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                    Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
                http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            // The default loggers write full request URIs, whose queries contain user names.
            .RemoveAllLoggers()
            .AddHttpMessageHandler<MaxioRetryHandler>();

        return services;
    }
}
