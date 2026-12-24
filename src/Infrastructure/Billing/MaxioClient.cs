using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient(HttpClient http, MaxioConcurrency concurrency)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    internal async Task<T> SendAsync<T>(string path, CancellationToken cancellationToken, object? body = null)
        where T : class => await SendCoreAsync<T>(path, cancellationToken, body, allowMissing: false)
            ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<T?> FindAsync<T>(string path, CancellationToken cancellationToken) where T : class =>
        SendCoreAsync<T>(path, cancellationToken, null, allowMissing: true);

    private async Task<T?> SendCoreAsync<T>(string path, CancellationToken cancellationToken, object? body, bool allowMissing)
        where T : class
    {
        // Preserve a configured base path even when the override has no trailing slash.
        var url = http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        await concurrency.Requests.WaitAsync(cancellationToken);
        try
        {
            if (concurrency.IsThrottled)
                throw new BillingException(BillingFailure.Unavailable);

            using var response = await http.SendAsync(request, cancellationToken);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound when allowMissing:
                    return null;
                case HttpStatusCode.TooManyRequests:
                    concurrency.BackOff();
                    throw new BillingException(BillingFailure.Unavailable);
                case HttpStatusCode.Conflict:
                    throw new BillingException(BillingFailure.Pending);
                case HttpStatusCode.UnprocessableEntity:
                    throw new BillingException(BillingFailure.Rejected);
                case HttpStatusCode.ServiceUnavailable:
                    throw new BillingException(BillingFailure.Unavailable);
            }

            // Never forward provider bodies, request URLs, or transport errors to shoppers.
            if (!response.IsSuccessStatusCode)
                throw new BillingException(BillingFailure.InvalidResponse);

            return await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
        {
            throw new BillingException(BillingFailure.InvalidResponse);
        }
        finally
        {
            concurrency.Requests.Release();
        }
    }
}
