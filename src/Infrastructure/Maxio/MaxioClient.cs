using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly MaxioRequestLimits _limits;
    private readonly ILogger<MaxioClient> _logger;

    public MaxioClient(HttpClient http, MaxioRequestLimits limits, ILogger<MaxioClient> logger)
    {
        _http = http;
        _limits = limits;
        _logger = logger;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken token) where T : class =>
        await SendAsync<T>(path, body, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken token) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, token, allowMissing: true);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token,
        bool allowMissing = false) where T : class
    {
        if (_limits.IsPaused)
            throw new BillingException(BillingError.Unavailable);

        // Keep a configured base path even when the override has no trailing slash.
        var address = _http.BaseAddress!.AbsoluteUri;
        var uri = address.EndsWith('/') ? address + path : address + "/" + path;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, uri);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Operation} returned {Status}", typeof(T).Name, (int)response.StatusCode);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    _limits.Pause();

                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict when body != null => BillingError.Pending,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout or >= HttpStatusCode.InternalServerError
                        => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Unavailable);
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

internal record SiteResponse(Site Site);
internal record Site(string Currency, bool Test);
internal record ProductResponse(Product Product);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval,
    string IntervalUnit, ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
internal record ProductFamily(string Handle);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, Customer Customer, Product? Product, string State,
    long? ProductPriceInCents, string Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
