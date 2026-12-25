using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MaxioOptions>(configuration.GetSection(MaxioOptions.SectionName));
        services.AddScoped<EnrollmentGate>();
        services.AddScoped<SubscriptionService>();
        services.AddHttpClient<MaxioClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            client.BaseAddress = options.GetBaseAddress();
            client.Timeout = TimeSpan.FromSeconds(15);
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (client.BaseAddress is not null && !string.IsNullOrWhiteSpace(options.ApiKey))
            {
                // BasicAuth in the vendored Maxio OpenAPI contract: API key as username, x as password.
                var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ApiKey + ":x"));
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
            }
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    }
}
