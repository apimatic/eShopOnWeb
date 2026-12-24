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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private readonly HttpClient _http;
    private readonly MaxioConcurrency _limits;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, MaxioConcurrency limits, ILogger<MaxioClient> logger)
    {
        _limits = limits;
        _logger = logger;
        _http = http;
        _http.BaseAddress = options.Value.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false) where T : class
    {
        await _limits.Requests.WaitAsync(ct);
        try
        {
            if (_limits.IsPaused) throw new BillingException(BillingFailure.Unavailable);

            // Keep an override's path prefix even when it has no trailing slash.
            var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) _limits.Pause();
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity when body is not null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _logger.LogWarning("Maxio request for {Resource} failed: {ErrorType}", typeof(T).Name, ex.GetType().Name);
            throw new BillingException(ex is JsonException ? BillingFailure.InvalidResponse : BillingFailure.Unavailable);
        }
        finally
        {
            _limits.Requests.Release();
        }
    }
}
