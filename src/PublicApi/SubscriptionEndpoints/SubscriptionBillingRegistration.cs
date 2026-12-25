using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionBillingRegistration
{
    internal static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection(MaxioSettings.Section);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        if (settings.IsConfigured && !environment.IsDevelopment() &&
            string.IsNullOrWhiteSpace(configuration[JwtSigningKey.ConfigurationKey]))
        {
            throw new InvalidOperationException($"Configure {JwtSigningKey.ConfigurationKey} before enabling subscription billing outside Development.");
        }

        services.Configure<MaxioSettings>(section);
        services.AddHttpClient<MaxioClient>((provider, client) =>
        {
            var options = provider.GetRequiredService<IOptions<MaxioSettings>>().Value;
            if (options.GetBaseAddress(environment.IsDevelopment()) is not { } address) return;
            client.BaseAddress = address;
            client.Timeout = TimeSpan.FromSeconds(12);
            client.MaxResponseContentBufferSize = 16 * 1024 * 1024;
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ApiKey + ":x")));
        })
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers(); // Log operation names/status in MaxioClient without credentials, references, or responses.
        services.AddScoped(provider => new SubscriptionBilling(provider.GetRequiredService<MaxioClient>(),
            provider.GetRequiredService<IOptions<MaxioSettings>>(), environment));
    }
}
