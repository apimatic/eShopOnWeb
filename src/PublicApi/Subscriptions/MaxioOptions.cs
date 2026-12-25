using System;
using System.Text;
using System.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioOptions
{
    public const string SectionName = "Maxio";

    public string ApiKey { get; set; } = string.Empty;
    public string Subdomain { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName))
            .Validate(options => !string.IsNullOrWhiteSpace(options.ApiKey), "Maxio:ApiKey is required.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.Subdomain), "Maxio:Subdomain is required.")
            .Validate(options => !string.IsNullOrWhiteSpace(options.ProductFamilyHandle), "Maxio:ProductFamilyHandle is required.")
            .Validate(options => string.IsNullOrWhiteSpace(options.BaseUrl) ||
                (Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri) && baseUri.Scheme == Uri.UriSchemeHttps),
                "Maxio:BaseUrl must be an absolute HTTPS URI when set.")
            .ValidateOnStart();

        services.AddHttpClient<IMaxioApiClient, MaxioApiClient>((serviceProvider, httpClient) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            var baseUrl = options.BaseUrl;
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                // The OpenAPI document declares US as the default environment and EU as
                // https://{site}.ebilling.maxio.com. Sandbox is an account mode, not a separate server in this contract.
                var environment = configuration["MAXIO_ENVIRONMENT"];
                var template = string.Equals(environment, "EU", StringComparison.OrdinalIgnoreCase)
                    ? "https://{site}.ebilling.maxio.com/"
                    : "https://{site}.chargify.com/";
                baseUrl = template.Replace("{site}", Uri.EscapeDataString(options.Subdomain), StringComparison.Ordinal);
            }

            httpClient.BaseAddress = new Uri(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);
            httpClient.Timeout = TimeSpan.FromSeconds(30);
            httpClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes(options.ApiKey + ":x"));
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        });

        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
