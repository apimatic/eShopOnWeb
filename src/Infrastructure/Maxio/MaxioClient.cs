using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// One client per configured site, shared by all shoppers.
public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly SemaphoreSlim _slots = new(4, 4);
    private long _resumeAt;

    public MaxioClient(HttpClient http, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, token) ?? throw new BillingException(BillingFailure.Upstream);

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken token) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, token, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken token) where T : class =>
        await SendAsync<T>(path, body, token) ?? throw new BillingException(BillingFailure.Upstream);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token,
        bool allowMissing = false) where T : class
    {
        await _slots.WaitAsync(token);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref _resumeAt))
                throw new BillingException(BillingFailure.Unavailable);

            // Preserve an override's path prefix even when it has no trailing slash.
            var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body != null) request.Content = JsonContent.Create(body, options: _json);

            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Billing {Operation} returned HTTP {StatusCode}", typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    Interlocked.Exchange(ref _resumeAt, Environment.TickCount64 + 120_000);
                    throw new BillingException(BillingFailure.Unavailable);
                }
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Unconfirmed,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    _ => BillingFailure.Upstream
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(_json, token)
                ?? throw new BillingException(BillingFailure.Upstream);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                    ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            // No URLs, response bodies, authorization headers or customer data in logs/errors.
            _logger.LogWarning("Billing {Operation} failed: {Reason}", typeof(T).Name, ex.GetType().Name);
            throw new BillingException(BillingFailure.Upstream);
        }
        finally
        {
            _slots.Release();
        }
    }
}
