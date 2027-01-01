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

namespace Microsoft.eShopWeb.Infrastructure.Billing;

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    private readonly MaxioOptions _options;

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        _http = http;
        _logger = logger;
        _options = options.Value;
        _http.BaseAddress = _options.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X")));
    }

    internal string FamilyHandle => _options.ProductFamilyHandle;

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, false, token) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken token) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", null, true, token);

    internal async Task<T> PostAsync<T>(string path, object payload, CancellationToken token) where T : class =>
        await SendAsync<T>(path, payload, false, token) ?? throw new BillingException(BillingError.InvalidResponse);

    private async Task<T?> SendAsync<T>(string path, object? payload, bool allowMissing, CancellationToken token)
        where T : class
    {
        if (_http.BaseAddress == null || string.IsNullOrWhiteSpace(_options.ApiKey) || string.IsNullOrWhiteSpace(FamilyHandle))
        {
            _logger.LogError("Maxio billing configuration is missing or invalid.");
            throw new BillingException(BillingError.Unavailable);
        }

        // Preserve a configured path prefix even when the base address has no trailing slash.
        var address = _http.BaseAddress.AbsoluteUri.TrimEnd('/') + "/" + path;
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, address);
        if (payload != null)
        {
            request.Content = JsonContent.Create(payload, options: Json);
        }

        try
        {
            using var response = await _http.SendAsync(request, token);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} returned {StatusCode}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout => BillingError.Unavailable,
                    >= HttpStatusCode.InternalServerError => BillingError.Unavailable,
                    _ => BillingError.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingError.InvalidResponse);
        }
        catch (JsonException)
        {
            throw new BillingException(BillingError.InvalidResponse);
        }
        catch (HttpRequestException)
        {
            throw new BillingException(BillingError.Unavailable);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new BillingException(BillingError.Unavailable);
        }
    }
}

internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
internal record ProductFamily(string Handle);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, string State, string Currency, Product? Product, Customer Customer,
    DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
