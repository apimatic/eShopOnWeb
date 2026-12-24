using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// One site per host. Bound both outbound concurrency and the number of local locks.
public sealed class MaxioLimits
{
    private readonly SemaphoreSlim[] _signups = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    internal SemaphoreSlim Requests { get; } = new(4, 4);
    internal long ResumeAt;

    internal SemaphoreSlim ForShopper(string id) => _signups[(uint)id.GetHashCode() % _signups.Length];
}

public sealed class MaxioClient(HttpClient http, MaxioLimits limits, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, false, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, true, ct);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, false, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, bool lookup, CancellationToken ct) where T : class
    {
        await limits.Requests.WaitAsync(ct);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref limits.ResumeAt))
                throw new BillingException(BillingFailure.Unavailable);

            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await http.SendAsync(request, ct);
            if (lookup && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Maxio {Method} for {Resource} returned {Status}", request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    Interlocked.Exchange(ref limits.ResumeAt, Environment.TickCount64 + 120_000);

                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException)
        {
            logger.LogWarning("Unexpected Maxio {Resource} response", typeof(T).Name);
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogWarning("Maxio {Resource} request failed: {Error}", typeof(T).Name, e.GetType().Name);
            throw new BillingException(BillingFailure.Unavailable);
        }
        finally
        {
            limits.Requests.Release();
        }
    }
}
