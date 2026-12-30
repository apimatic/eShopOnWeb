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
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> options, ILogger<MaxioClient> logger)
    {
        var settings = options.Value;
        _http = http;
        _logger = logger;
        _http.BaseAddress = settings.GetBaseAddress();
        FamilyHandle = settings.ProductFamilyHandle!;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.ApiKey}:x")));
    }

    internal async Task<T> GetAsync<T>(string path, CancellationToken token) where T : class =>
        await SendAsync<T>(path, null, token) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal async Task<T> PostAsync<T>(string path, object body, CancellationToken token) where T : class =>
        await SendAsync<T>(path, body, token) ?? throw new BillingException(BillingFailure.InvalidResponse);

    internal Task<CustomerResponse?> FindCustomerAsync(string reference, CancellationToken token) =>
        SendAsync<CustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}",
            null, token, allowMissing: true);

    private async Task<T?> SendAsync<T>(string path, object? body, CancellationToken token, bool allowMissing = false)
        where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null)
        {
            request.Content = JsonContent.Create(body, options: Json);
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
                // Never forward upstream bodies, which can include payment or customer details.
                _logger.LogWarning("Maxio {Method} returned HTTP {StatusCode}", request.Method, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    HttpStatusCode.RequestTimeout or HttpStatusCode.GatewayTimeout => BillingFailure.Timeout,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, token)
                ?? throw new BillingException(BillingFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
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

internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle);
internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval, string? IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);
internal record SubscriptionResponse(MaxioSubscription? Subscription);
internal record MaxioSubscription(long Id, Customer? Customer, Product? Product, string? State,
    long? ProductPriceInCents, string? Currency, DateTimeOffset? NextAssessmentAt);
