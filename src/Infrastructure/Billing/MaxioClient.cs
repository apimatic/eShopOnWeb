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

// Shared by all requests to the site's single API account, not per shopper.
public sealed class MaxioRequestLimits
{
    internal readonly SemaphoreSlim Slots = new(4, 4);
    internal long ResumeAt;
}

public sealed class MaxioClient(HttpClient http, MaxioRequestLimits limits, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct, allowMissing: true);

    // A lost response or duplicate token doesn't tell us whether the write committed.
    // Reconcile by reference, never by replaying a POST with a new token.
    internal async Task<(T Result, bool Created)> CreateAsync<T>(string path, object body,
        Func<Task<T?>> reconcile, CancellationToken ct) where T : class
    {
        try
        {
            var result = await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
            return (result, true);
        }
        catch (BillingException ex) when (ex.Failure is BillingFailure.Unavailable or BillingFailure.Rejected)
        {
            var existing = await reconcile();
            if (existing is null) throw;
            return (existing, false);
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false)
        where T : class
    {
        await limits.Slots.WaitAsync(ct);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref limits.ResumeAt))
                throw new BillingException(BillingFailure.Unavailable);

            // Appending preserves a configured base path even without a trailing slash.
            var url = http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
            using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body is not null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Method} returned {Status}", request.Method, response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    Interlocked.Exchange(ref limits.ResumeAt, Environment.TickCount64 + 120_000);

                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body is not null => BillingFailure.Rejected,
                    HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
                        => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new JsonException();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingFailure.Unavailable);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        finally
        {
            limits.Slots.Release();
        }
    }
}
