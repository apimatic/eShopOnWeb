using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public enum BillingFailure { Unavailable, Rejected, InvalidResponse, Timeout }

public sealed class MaxioException(BillingFailure failure) : Exception("Billing request failed.")
{
    public BillingFailure Failure { get; } = failure;
}

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        var settings = options.Value;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        Family = settings.ProductFamilyHandle!;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, token) ?? throw new MaxioException(BillingFailure.InvalidResponse);

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken token) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, token, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken token) where T : class =>
        await SendAsync<T>(path, body, token) ?? throw new MaxioException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token,
        bool allowMissing = false) where T : class
    {
        // Preserve a proxy's path prefix even when BaseUrl has no trailing slash.
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned {StatusCode}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new MaxioException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity when body != null
                        => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
                        => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new MaxioException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new MaxioException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new MaxioException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new MaxioException(BillingFailure.InvalidResponse);
        }
    }
}
