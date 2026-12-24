using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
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

    public MaxioClient(HttpClient http, ILogger logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, false, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    public Task<T?> LookupAsync<T>(string resource, string reference, CancellationToken ct) where T : class =>
        SendAsync<T>($"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, ct);

    public async Task<(T Value, bool Created)> GetOrCreateAsync<T>(string resource, string reference, object body,
        CancellationToken ct) where T : class
    {
        var existing = await LookupAsync<T>(resource, reference, ct);
        if (existing != null) return (existing, false);

        try
        {
            var created = await SendAsync<T>($"{resource}.json", body, false, ct);
            return (created ?? throw new BillingException(BillingFailure.InvalidResponse), true);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            // A concurrent writer can win between lookup and insert. Only accept a verified
            // resource on re-read; never retry a POST or treat other validation errors as success.
            existing = await LookupAsync<T>(resource, reference, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, bool lookup, CancellationToken ct) where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (lookup && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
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
            throw new BillingException(BillingFailure.InvalidResponse);
        }
    }
}
