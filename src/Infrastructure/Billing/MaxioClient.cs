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

public sealed class MaxioClient(HttpClient http, MaxioLimits limits, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(HttpMethod.Get, path, null, false, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, true, ct);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(HttpMethod.Post, path, body, false, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, bool allowMissing, CancellationToken ct)
        where T : class
    {
        await limits.Requests.WaitAsync(ct);
        try
        {
            if (limits.IsThrottled) throw new BillingException(BillingError.Unavailable);

            // Treat an override path as a prefix even if it has no trailing slash.
            var address = http.BaseAddress!.AbsoluteUri;
            using var request = new HttpRequestMessage(method, address + (address.EndsWith('/') ? "" : "/") + path);
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                // Error bodies can contain customer data. Never log or forward them.
                logger.LogWarning("Maxio {Method} for {Resource} returned {StatusCode}", method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests) limits.Pause();
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingError.Conflict,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingError.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingError.Timeout,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingError.InvalidResponse);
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
        finally
        {
            limits.Requests.Release();
        }
    }
}
