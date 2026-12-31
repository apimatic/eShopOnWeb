using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:x"));
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
        }
    }

    internal string FamilyHandle => !string.IsNullOrWhiteSpace(_options.ProductFamilyHandle)
        ? _options.ProductFamilyHandle : throw new BillingException(BillingError.Unavailable);

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, ct, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        if (_http.BaseAddress == null || _http.DefaultRequestHeaders.Authorization == null)
        {
            throw new BillingException(BillingError.Unavailable);
        }

        // Preserve a configured base path even when the override has no trailing slash.
        var url = _http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                // Customer-Error-Response and Error-List-Response can contain PII.
                // Never log or forward their raw messages.
                _logger.LogWarning("Maxio {Method} for {Resource} returned {StatusCode}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null =>
                        await ReadRejectionAsync(response.Content, typeof(T) == typeof(CustomerResponse), ct),
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingError.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingError.Timeout,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingError.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
    }

    private static async Task<BillingError> ReadRejectionAsync(HttpContent content, bool customer, CancellationToken ct)
    {
        var body = await content.ReadFromJsonAsync<JsonElement>(Json, ct);
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("errors", out var errors))
        {
            // Error-List-Response, also one branch of Customer-Error-Response.
            if (errors.ValueKind == JsonValueKind.Array &&
                errors.EnumerateArray().All(error => error.ValueKind == JsonValueKind.String))
            {
                return BillingError.Rejected;
            }
            if (customer && errors.ValueKind == JsonValueKind.Object &&
                errors.TryGetProperty("customer", out var message) && message.ValueKind == JsonValueKind.String)
            {
                return BillingError.Rejected;
            }
        }
        return BillingError.InvalidResponse;
    }
}
