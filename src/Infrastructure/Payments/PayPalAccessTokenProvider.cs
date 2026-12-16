using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

public class PayPalAccessTokenProvider
{
    private readonly PayPalHttpClientProvider _httpClientProvider;
    private readonly IOptions<PayPalOptions> _options;
    private readonly ILogger<PayPalAccessTokenProvider> _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private string? _accessToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    public PayPalAccessTokenProvider(
        PayPalHttpClientProvider httpClientProvider,
        IOptions<PayPalOptions> options,
        ILogger<PayPalAccessTokenProvider> logger)
    {
        _httpClientProvider = httpClientProvider;
        _options = options;
        _logger = logger;
    }

    public async Task<string> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _expiresAt)
        {
            return _accessToken;
        }

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (!forceRefresh && _accessToken is not null && DateTimeOffset.UtcNow < _expiresAt)
            {
                return _accessToken;
            }

            var options = _options.Value;
            var baseUrl = options.ResolveBaseUrl();
            var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/oauth2/token");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ClientId}:{options.ClientSecret}"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            request.Content = new StringContent("grant_type=client_credentials", Encoding.UTF8, "application/x-www-form-urlencoded");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            var client = _httpClientProvider.Client;
            using var response = await client.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogError("PayPal token request failed with status {StatusCode}", (int)response.StatusCode);
                throw PayPalClient.BuildError(response.StatusCode, body);
            }

            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var token = PayPalClient.GetString(root, "access_token");
            if (string.IsNullOrWhiteSpace(token))
            {
                throw new PayPalApiException((int)response.StatusCode, "INVALID_TOKEN_RESPONSE", "PayPal did not return an access token.");
            }

            var expiresIn = PayPalClient.GetInt(root, "expires_in") ?? 300;
            _accessToken = token;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn > 120 ? expiresIn - 60 : Math.Max(15, expiresIn / 2));
            return _accessToken;
        }
        finally
        {
            _lock.Release();
        }
    }
}
