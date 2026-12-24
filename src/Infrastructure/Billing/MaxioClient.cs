using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Only project the billing fields we need. In particular, never forward customer or payment data.
internal record SiteResponse(Site Site);
internal record Site(string Currency);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle);
internal record Product(string Handle, string Name, long? PriceInCents, int? Interval, string IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string? Reference, string State, string Currency,
    DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, Customer Customer, Product? Product);

internal class MaxioClient(HttpClient http)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    public Task<T?> LookupAsync<T>(string path, CancellationToken ct) where T : class =>
        SendAsync<T>(path, null, ct, allowNotFound: true);

    // Maxio enforces unique references on both resources. If another instance wins the race,
    // resolve the reference again rather than retrying a billing mutation or assuming any 422 is success.
    public async Task<(T Value, bool Created)> FindOrCreateAsync<T>(string resource, string reference,
        object body, CancellationToken ct) where T : class
    {
        var lookup = $"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}";
        var existing = await LookupAsync<T>(lookup, ct);
        if (existing != null) return (existing, false);

        try
        {
            var created = await SendAsync<T>($"{resource}.json", body, ct);
            return (created ?? throw new BillingException(BillingFailure.InvalidResponse), true);
        }
        catch (BillingException ex) when (ex.Failure == BillingFailure.Rejected)
        {
            existing = await LookupAsync<T>(lookup, ct);
            if (existing == null) throw;
            return (existing, false);
        }
    }

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct,
        bool allowNotFound = false) where T : class
    {
        // Preserve an override's path prefix with or without a trailing slash.
        var url = $"{http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await http.SendAsync(request, ct);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError
                        => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (JsonException ex)
        {
            throw new BillingException(BillingFailure.InvalidResponse, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new BillingException(BillingFailure.Unavailable, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BillingException(BillingFailure.Unavailable, ex);
        }
    }
}
