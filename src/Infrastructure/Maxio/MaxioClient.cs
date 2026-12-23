using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string Family { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _logger = logger;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
        Family = settings.ProductFamilyHandle!;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class
        => await SendAsync<T>(path, null, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<CustomerResponse?> LookupAsync(string reference, CancellationToken token)
        => SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, token, allowMissing: true);

    internal async Task<T> CreateAsync<T>(string path, object body, CancellationToken token) where T : class
        => await SendAsync<T>(path, body, token) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token,
        bool allowMissing = false) where T : class
    {
        // Keep an override's path prefix even when it has no trailing slash.
        var url = _http.BaseAddress!.AbsoluteUri;
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post,
            url + (url.EndsWith('/') ? "" : "/") + path);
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
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict => BillingError.Conflict,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingError.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingError.Timeout,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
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

internal record SiteResponse(Site? Site);
internal record Site(string? Currency, bool? RelationshipInvoicingEnabled);
internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval, string? IntervalUnit,
    ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);
internal record SubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription(long Id, Customer? Customer, Product? Product, long? ProductPriceInCents,
    string? Currency, string? State, DateTimeOffset? NextAssessmentAt);
