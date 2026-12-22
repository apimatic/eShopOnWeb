using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Applies the spec-mandated HTTP settings (base address, Basic-auth credentials, timeout,
/// Accept header) to an <see cref="HttpClient"/> destined for the Maxio API. Kept as a static
/// helper so it can be unit-tested independently of the DI container.
/// </summary>
public static class MaxioHttpClientSetup
{
    private const int ApiTimeoutSeconds = 30;

    public static void Configure(HttpClient httpClient, MaxioOptions options)
    {
        if (options is null)
        {
            throw new ArgumentNullException(nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new MaxioConfigurationException(
                $"Maxio:ApiKey is not configured. Provide the Maxio API key in the \"{MaxioOptions.SectionName}\" configuration section (e.g. load the MAXIO_API_KEY environment variable into .NET user-secrets).");
        }

        httpClient.BaseAddress = options.ResolveBaseUrl();
        httpClient.Timeout = TimeSpan.FromSeconds(ApiTimeoutSeconds);
        httpClient.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");

        // Spec securitySchemes.BasicAuth: "The username is a Maxio Chargify API key. The password is x."
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"{options.ApiKey}:x"));
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }
}