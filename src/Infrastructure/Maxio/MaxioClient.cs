using System;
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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.Value.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:X");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credentials));
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken cancellationToken)
    {
        var path = $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var result = await SendAsync<CustomerResponse>(path, null, cancellationToken, allowMissing: true);
        return result == null ? null : result.Customer ?? throw new BillingException(BillingError.InvalidResponse);
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(path, null, cancellationToken) ?? throw new BillingException(BillingError.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class =>
        await SendAsync<T>(path, body, cancellationToken) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken cancellationToken,
        bool allowMissing = false) where T : class
    {
        // Preserve a configured path prefix even when BaseUrl has no trailing slash.
        var address = _http.BaseAddress!.AbsoluteUri;
        var uri = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                _logger.LogWarning("Billing {Method} returned HTTP {StatusCode}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingError.InProgress,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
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
}
