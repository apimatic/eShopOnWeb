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

public sealed class MaxioClient
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _logger = logger;
        _http = http;
        _http.BaseAddress = settings.GetBaseAddress();
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:X")));
        FamilyHandle = settings.ProductFamilyHandle!;
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken ct) where T : class
        => await SendAsync<T>(path, ct) ?? throw new BillingException(BillingError.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken ct) where T : class
        => await SendAsync<T>(path, ct, body) ?? throw new BillingException(BillingError.InvalidResponse);

    internal Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken ct)
        => SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            ct, allowMissing: true);

    private async Task<T?> SendAsync<T>(string path, CancellationToken ct, object? body = null,
        bool allowMissing = false) where T : class
    {
        try
        {
            using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
            if (body != null)
                request.Content = JsonContent.Create(body, options: Json);

            using var response = await _http.SendAsync(request, ct);
            if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Maxio {Method} for {Resource} returned {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict when body != null => BillingError.Conflict,
                    HttpStatusCode.UnprocessableEntity when body != null => BillingError.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingError.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingError.Timeout,
                    _ => BillingError.InvalidResponse
                });
            }
            return await response.Content.ReadFromJsonAsync<T>(Json, ct)
                ?? throw new BillingException(BillingError.InvalidResponse);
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
    }
}

internal record SiteResponse(Site Site);
internal record Site(string Currency);
internal record ProductResponse(Product Product);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    Family ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireShippingAddress);
internal record Family(string Handle);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, Customer Customer, Product? Product, string State,
    string Currency, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt);
