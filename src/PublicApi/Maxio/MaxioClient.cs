using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public sealed class MaxioClient : IMaxioClient, IDisposable
{
    private const int PageSize = 200;
    private const int MaxPages = 10000;
    private readonly HttpClient _http;
    private readonly string _authorization;
    private readonly string _familyHandle;
    private static readonly JsonSerializerOptions JsonOptions = new();

    public Uri BaseUri { get; }

    // When supplying a custom HttpClient, disable automatic redirects and retries, especially for POST.
    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        var settings = options?.Value ?? throw new ArgumentNullException(nameof(options));
        BaseUri = settings.ValidateAndGetBaseUri();
        _familyHandle = settings.ProductFamilyHandle!;
        _authorization = Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x"));
    }

    public async Task<IReadOnlyList<MaxioProduct>> ListActiveProductsAsync(CancellationToken cancellationToken = default)
    {
        string path = $"product_families/handle:{Uri.EscapeDataString(_familyHandle)}/products.json?include_archived=false";
        var products = await GetPagesAsync<ProductEnvelope, MaxioProduct>(path, x => x.Product, x => x.Id, cancellationToken);
        return products.Where(p => p.ArchivedAt == null).ToArray();
    }

    public async Task<MaxioCustomer?> LookupCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        RequireText(reference, nameof(reference));
        string path = $"customers.json?q={Uri.EscapeDataString(reference)}";
        var customers = await GetPagesAsync<CustomerEnvelope, MaxioCustomer>(path, x => x.Customer, x => x.Id, cancellationToken);
        // Search is not an exact lookup. Only the unique reference itself is authoritative.
        var matches = customers.Where(x => string.Equals(x.Reference, reference, StringComparison.Ordinal)).ToArray();
        if (matches.Length > 1) throw new MaxioApiException(MaxioFailureKind.InvalidResponse);
        return matches.SingleOrDefault();
    }

    public async Task<MaxioCustomer> GetCustomerAsync(long id, CancellationToken cancellationToken = default)
    {
        RequireId(id, nameof(id));
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Get, $"customers/{id}.json", null, HttpStatusCode.OK, cancellationToken);
        return RequireEntity(envelope.Customer, x => x.Id);
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
    {
        if (customer == null) throw new ArgumentNullException(nameof(customer));
        RequireText(customer.FirstName, nameof(customer.FirstName));
        RequireText(customer.LastName, nameof(customer.LastName));
        RequireText(customer.Email, nameof(customer.Email));
        RequireText(customer.Reference, nameof(customer.Reference));
        var envelope = await SendAsync<CustomerEnvelope>(HttpMethod.Post, "customers.json", new { customer }, HttpStatusCode.OK, cancellationToken);
        return RequireEntity(envelope.Customer, x => x.Id);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken cancellationToken = default)
    {
        RequireId(customerId, nameof(customerId));
        RequireText(productHandle, nameof(productHandle));
        RequireText(reference, nameof(reference));
        // No card is collected by this flow: use the documented invoice/remittance
        // collection method rather than attempting an immediate automatic charge.
        var body = new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = "remittance" } };
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Post, "subscriptions.json", body, HttpStatusCode.Created, cancellationToken);
        return RequireEntity(envelope.Subscription, x => x.Id);
    }

    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        RequireId(customerId, nameof(customerId));
        // This operation documents no pagination parameters and describes the result as all subscriptions.
        var envelopes = await SendAsync<List<SubscriptionEnvelope>>(HttpMethod.Get, $"customers/{customerId}/subscriptions.json", null, HttpStatusCode.OK, cancellationToken);
        return envelopes.Select(x => RequireEntity(x?.Subscription, s => s.Id)).ToArray();
    }

    public async Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken cancellationToken = default)
    {
        RequireId(id, nameof(id));
        var envelope = await SendAsync<SubscriptionEnvelope>(HttpMethod.Get, $"subscriptions/{id}.json", null, HttpStatusCode.OK, cancellationToken);
        return RequireEntity(envelope.Subscription, x => x.Id);
    }

    private async Task<IReadOnlyList<TEntity>> GetPagesAsync<TEnvelope, TEntity>(string path,
        Func<TEnvelope, TEntity?> select, Func<TEntity, long> id, CancellationToken cancellationToken)
        where TEnvelope : class where TEntity : class
    {
        var results = new List<TEntity>();
        var pageSignatures = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; page <= MaxPages; page++)
        {
            var items = await SendAsync<List<TEnvelope>>(HttpMethod.Get, $"{path}&page={page}&per_page={PageSize}", null, HttpStatusCode.OK, cancellationToken);
            if (items.Count == 0) return results;
            var entities = items.Select(item => RequireEntity(item == null ? null : select(item), id)).ToArray();
            // A server ignoring the page parameter must not cause an unbounded loop.
            if (!pageSignatures.Add(string.Join(",", entities.Select(id))))
                throw new MaxioApiException(MaxioFailureKind.InvalidResponse);
            results.AddRange(entities);
        }
        throw new MaxioApiException(MaxioFailureKind.InvalidResponse);
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, HttpStatusCode expectedStatus, CancellationToken cancellationToken)
        where T : class
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseUri, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _authorization);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode != expectedStatus)
                throw new MaxioApiException(MaxioFailureKind.Http, response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            var result = await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken);
            return result ?? throw new MaxioApiException(MaxioFailureKind.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MaxioApiException(MaxioFailureKind.Transport);
        }
        catch (HttpRequestException)
        {
            throw new MaxioApiException(MaxioFailureKind.Transport);
        }
        catch (IOException)
        {
            throw new MaxioApiException(MaxioFailureKind.Transport);
        }
        catch (JsonException)
        {
            throw new MaxioApiException(MaxioFailureKind.InvalidResponse);
        }
    }

    private static T RequireEntity<T>(T? entity, Func<T, long> id) where T : class
    {
        if (entity == null || id(entity) <= 0) throw new MaxioApiException(MaxioFailureKind.InvalidResponse);
        return entity;
    }

    private static void RequireText(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A nonempty value is required.", name);
    }

    private static void RequireId(long id, string name)
    {
        if (id <= 0) throw new ArgumentOutOfRangeException(name);
    }

    public void Dispose() => _http.Dispose();

    private sealed class ProductEnvelope { [JsonPropertyName("product")] public MaxioProduct? Product { get; set; } }
    private sealed class CustomerEnvelope { [JsonPropertyName("customer")] public MaxioCustomer? Customer { get; set; } }
    private sealed class SubscriptionEnvelope { [JsonPropertyName("subscription")] public MaxioSubscription? Subscription { get; set; } }
}
