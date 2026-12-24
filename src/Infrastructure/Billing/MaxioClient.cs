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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

internal sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public MaxioClient(HttpClient http, MaxioOptions options, ILogger logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    public async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException();

    public Task<T?> FindAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct, allowMissing: true);

    public Task<T?> LookupAsync<T>(string resource, string reference, CancellationToken ct) where T : class =>
        FindAsync<T>($"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}", ct);

    // Both resources have site-unique references. A concurrent signup can win between GET and POST.
    // Only recover a validation conflict by reading the exact reference; never blindly repeat a POST.
    public async Task<(T Value, bool Created)> GetOrCreateAsync<T>(string resource, string reference,
        object body, CancellationToken ct) where T : class
    {
        var existing = await LookupAsync<T>(resource, reference, ct);
        if (existing != null) return (existing, false);

        try
        {
            var created = await SendAsync<T>($"{resource}.json", body, ct);
            return (created ?? throw new BillingException(), true);
        }
        catch (BillingException e) when (e.Failure == BillingFailure.Rejected)
        {
            existing = await LookupAsync<T>(resource, reference, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} returned HTTP {Status}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException();
        }
    }
}
