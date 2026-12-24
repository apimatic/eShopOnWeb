using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly SemaphoreSlim _slots = new(4, 4);
    private long _pausedUntil;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.Value.GetBaseAddress();
        var credentials = Encoding.UTF8.GetBytes($"{options.Value.ApiKey}:X");
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(credentials));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, null, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken ct) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, ct, allowMissing: true);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class =>
        await SendAsync<T>(path, body, ct) ?? throw new BillingException(BillingFailure.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken ct, bool allowMissing = false) where T : class
    {
        await _slots.WaitAsync(ct);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref _pausedUntil))
                throw new BillingException(BillingFailure.Unavailable);

            // Append rather than resolve a relative URI: an override can include a path prefix without a trailing slash.
            var url = _http.BaseAddress!.AbsoluteUri.TrimEnd('/') + "/" + path;
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            if (body != null) request.Content = JsonContent.Create(body, options: Json);
            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio returned {Status} for {Operation}", (int)response.StatusCode, typeof(T).Name);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    Interlocked.Exchange(ref _pausedUntil, Environment.TickCount64 + 120_000);

                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingFailure.Pending,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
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
        finally
        {
            _slots.Release();
        }
    }

    public void Dispose()
    {
        _http.Dispose();
        _slots.Dispose();
    }
}

internal record SiteResponse(Site? Site);
internal record Site(string? Currency, bool Test, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product? Product);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    Family? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
internal record Family(string? Handle, DateTimeOffset? ArchivedAt);
internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record SubscriptionResponse(Subscription? Subscription);
internal record Subscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents, string? Currency,
    string? State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
