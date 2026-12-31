using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Only deserialize the fields used by billing. Never surface upstream bodies, headers or URLs.
public sealed class MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal string FamilyHandle => options.Value.ProductFamilyHandle;

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(HttpMethod.Get, path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(HttpMethod.Get, path, null, ct, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(HttpMethod.Post, path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct,
        bool allowMissing = false) where T : class
    {
        if (http.BaseAddress == null)
            options.Value.Configure(http);

        // Preserve a configured path prefix even when BaseUrl has no trailing slash.
        var address = http.BaseAddress!.AbsoluteUri;
        var url = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(method, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                logger.LogWarning("Maxio {Method} returned status {Status}", method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Pending,
                    HttpStatusCode.UnprocessableEntity when method == HttpMethod.Post => BillingFailure.Rejected,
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
