using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions _json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options)
    {
        options.Value.ConfigureClient(http);
        _http = http;
        FamilyHandle = options.Value.ProductFamilyHandle;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken token) where T : class =>
        await SendAsync<T>(path, body, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken token) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, token, allowNotFound: true);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token, bool allowNotFound = false) where T : class
    {
        // Preserve a configured proxy path, including when BaseUrl lacks a trailing slash.
        var url = $"{_http.BaseAddress!.AbsoluteUri.TrimEnd('/')}/{path}";
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
        if (body != null) request.Content = JsonContent.Create(body, options: _json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowNotFound && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(_json, token)
                ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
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
    }
}

internal sealed record CustomerResponse(Customer? Customer);
internal sealed record Customer(long Id, string? Reference);
internal sealed record ProductResponse(Product? Product);
internal sealed record ProductFamily(string? Handle);
internal sealed record Product(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
internal sealed record SubscriptionResponse(MaxioSubscription? Subscription);
internal sealed record MaxioSubscription(long Id, Product? Product, Customer? Customer, string? State,
    string? Currency, DateTimeOffset? NextAssessmentAt);
