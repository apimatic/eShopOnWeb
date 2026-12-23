using System;
using System.Collections.Generic;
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
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly HttpClient _http;
    private readonly ILogger<MaxioClient> _logger;
    internal string FamilyHandle { get; }

    public MaxioClient(HttpClient http, IOptions<MaxioOptions> settings, ILogger<MaxioClient> logger)
    {
        var options = settings.Value;
        _http = http;
        _logger = logger;
        _http.BaseAddress = options.GetBaseAddress();
        FamilyHandle = options.ProductFamilyHandle!;
        _http.Timeout = TimeSpan.FromSeconds(15);
        _http.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey}:x"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    internal async Task<Site> GetSiteAsync(CancellationToken ct)
    {
        var site = await SendAsync<SiteResponse>("site.json", ct);
        return !string.IsNullOrWhiteSpace(site.Site?.Currency) ? site.Site : throw InvalidResponse();
    }

    internal async Task<List<Product>> ListProductsAsync(CancellationToken ct)
    {
        const int pageSize = 200;
        var products = new List<Product>();
        var family = Uri.EscapeDataString(FamilyHandle);
        for (var page = 1; ; page++)
        {
            var rows = await SendAsync<ProductResponse[]>(
                $"product_families/handle:{family}/products.json?page={page}&per_page={pageSize}", ct);
            foreach (var row in rows)
                products.Add(row?.Product ?? throw InvalidResponse());

            if (rows.Length < pageSize)
                return products;
        }
    }

    internal async Task<Customer?> FindCustomerAsync(string reference, CancellationToken ct)
    {
        var result = await LookupAsync<CustomerResponse>("customers", reference, ct);
        return result == null ? null : result.Customer ?? throw InvalidResponse();
    }

    internal async Task<Customer> CreateCustomerAsync(string reference, string email, CancellationToken ct)
    {
        // Identity stores only an email. Both name fields are required by Create-Customer.
        var body = new { customer = new { reference, email, firstName = "eShop", lastName = "Shopper" } };
        var result = await SendAsync<CustomerResponse>("customers.json", ct, body);
        return result.Customer ?? throw InvalidResponse();
    }

    internal Task<SubscriptionResponse[]> ListSubscriptionsAsync(long customerId, CancellationToken ct) =>
        SendAsync<SubscriptionResponse[]>($"customers/{customerId}/subscriptions.json", ct);

    internal async Task<Subscription> CreateSubscriptionAsync(long customerId, string productHandle,
        string reference, Site site, CancellationToken ct)
    {
        // Cardless signup still incurs the initial invoice. Collection-Method.yaml
        // distinguishes Relationship Invoicing from the legacy Statements architecture.
        var paymentCollectionMethod = site.RelationshipInvoicingEnabled switch
        {
            true => "remittance",
            false => "invoice",
            null => throw InvalidResponse()
        };
        var body = new { subscription = new { customerId, productHandle, reference, paymentCollectionMethod } };
        var result = await SendAsync<SubscriptionResponse>("subscriptions.json", ct, body);
        return result.Subscription ?? throw InvalidResponse();
    }

    internal async Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken ct)
    {
        var result = await LookupAsync<SubscriptionResponse>("subscriptions", reference, ct);
        return result == null ? null : result.Subscription ?? throw InvalidResponse();
    }

    private Task<T?> LookupAsync<T>(string resource, string reference, CancellationToken ct) where T : class =>
        SendCoreAsync<T>($"{resource}/lookup.json?reference={Uri.EscapeDataString(reference)}", ct, null, allowMissing: true);

    private async Task<T> SendAsync<T>(string path, CancellationToken ct, object? body = null) where T : class =>
        await SendCoreAsync<T>(path, ct, body, allowMissing: false) ?? throw InvalidResponse();

    private async Task<T?> SendCoreAsync<T>(string path, CancellationToken ct, object? body, bool allowMissing) where T : class
    {
        using var request = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, path);
        if (body != null)
            request.Content = JsonContent.Create(body, options: Json);

        try
        {
            using var response = await _http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                if (allowMissing && response.StatusCode == HttpStatusCode.NotFound)
                    return null;

                // Customer-Error-Response and Error-List-Response can contain personal data.
                // Log only the operation and status, never the URL, credentials or error body.
                _logger.LogWarning("Maxio {Method} for {Resource} returned HTTP {Status}",
                    request.Method, typeof(T).Name, (int)response.StatusCode);
                throw new BillingException(response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity when body != null => BillingFailure.Rejected,
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable => BillingFailure.Unavailable,
                    _ => BillingFailure.InvalidResponse
                });
            }

            return await response.Content.ReadFromJsonAsync<T>(Json, ct) ?? throw InvalidResponse();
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
            throw InvalidResponse();
        }
    }

    internal static BillingException InvalidResponse() => new(BillingFailure.InvalidResponse);
}
