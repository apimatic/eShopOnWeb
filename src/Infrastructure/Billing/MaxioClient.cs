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

internal sealed class MaxioClient(HttpClient http, MaxioLimits limits, ILogger logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    public async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    public Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct, allowMissing: true);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false) where T : class
    {
        await limits.Requests.WaitAsync(ct);
        try
        {
            if (limits.IsPaused)
            {
                throw new BillingException(BillingFailure.Unavailable);
            }

            // Preserve any path prefix in the supplied base address, even without a trailing slash.
            var url = http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body != null)
            {
                request.Content = JsonContent.Create(body, options: Json);
            }

            using var response = await http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Billing {Method} for {Resource} returned {StatusCode}", request.Method, typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    limits.Pause();
                    throw new BillingException(BillingFailure.Unavailable);
                }
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Conflict,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    _ => BillingFailure.InvalidResponse
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);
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
        finally
        {
            limits.Requests.Release();
        }
    }
}
