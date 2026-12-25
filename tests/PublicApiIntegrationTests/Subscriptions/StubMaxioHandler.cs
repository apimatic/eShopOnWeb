using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.Subscriptions;

public sealed class StubMaxioHandler : HttpMessageHandler
{
    private const string CustomerLookupPath = "/customers/lookup.json";
    private const string SubscriptionLookupPath = "/subscriptions/lookup.json";
    private readonly ConcurrentDictionary<string, int> _customerIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _subscriptions = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<CapturedRequest> _requests = new();
    private int _customerCreateCount;
    private int _subscriptionCreateCount;
    private int _dropNextCustomerResponse;
    private int _dropNextSubscriptionResponse;

    public IReadOnlyCollection<CapturedRequest> Requests => _requests.ToArray();
    public int CustomerCreateCount => Volatile.Read(ref _customerCreateCount);
    public int SubscriptionCreateCount => Volatile.Read(ref _subscriptionCreateCount);

    public void Reset(bool dropCustomerResponse = false, bool dropSubscriptionResponse = false)
    {
        _customerIds.Clear();
        _subscriptions.Clear();
        while (_requests.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _customerCreateCount, 0);
        Interlocked.Exchange(ref _subscriptionCreateCount, 0);
        Interlocked.Exchange(ref _dropNextCustomerResponse, dropCustomerResponse ? 1 : 0);
        Interlocked.Exchange(ref _dropNextSubscriptionResponse, dropSubscriptionResponse ? 1 : 0);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        _requests.Enqueue(new CapturedRequest(request.Method, path, uri.Query, body));

        if (request.Method == HttpMethod.Get && path.EndsWith("/site.json", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, """{"site":{"currency":"USD","test":true,"relationship_invoicing_enabled":true}}""");
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, """[{"product":{"id":21,"handle":"stub-pro","name":"Stub Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}},{"product":{"id":22,"handle":"stub-basic","name":"Stub Basic","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false}}]""");
        }

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (request.Method == HttpMethod.Get && path.EndsWith(CustomerLookupPath, StringComparison.Ordinal))
        {
            var reference = query["reference"] ?? string.Empty;
            return _customerIds.TryGetValue(reference, out var customerId)
                ? CustomerResponse(reference, customerId)
                : Json(HttpStatusCode.NotFound, "{}");
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
        {
            using var document = JsonDocument.Parse(body!);
            var customer = document.RootElement.GetProperty("customer");
            var reference = customer.GetProperty("reference").GetString()!;
            var customerId = _customerIds.GetOrAdd(reference, _ => Interlocked.Increment(ref _customerCreateCount));
            if (Interlocked.Exchange(ref _dropNextCustomerResponse, 0) == 1)
            {
                throw new HttpRequestException("Simulated connection loss after Maxio accepted the customer.");
            }

            return CustomerResponse(reference, customerId);
        }

        if (request.Method == HttpMethod.Get && path.EndsWith(SubscriptionLookupPath, StringComparison.Ordinal))
        {
            var reference = query["reference"] ?? string.Empty;
            return _subscriptions.TryGetValue(reference, out var subscription)
                ? Json(HttpStatusCode.OK, subscription)
                : Json(HttpStatusCode.NotFound, "{}");
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            using var document = JsonDocument.Parse(body!);
            var data = document.RootElement.GetProperty("subscription");
            var reference = data.GetProperty("reference").GetString()!;
            var productHandle = data.GetProperty("product_handle").GetString()!;
            var subscription = SubscriptionResponse(reference, productHandle);
            _subscriptions.TryAdd(reference, subscription);
            Interlocked.Increment(ref _subscriptionCreateCount);

            if (Interlocked.Exchange(ref _dropNextSubscriptionResponse, 0) == 1)
            {
                throw new HttpRequestException("Simulated connection loss after Maxio accepted the subscription.");
            }

            return Json(HttpStatusCode.OK, subscription);
        }

        if (request.Method == HttpMethod.Get && path.Contains("/customers/", StringComparison.Ordinal) &&
            path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var result = _subscriptions.Values.ToArray();
            return Json(HttpStatusCode.OK, $"[{string.Join(',', result)}]");
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage CustomerResponse(string reference, int customerId) =>
        Json(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            customer = new
            {
                id = customerId,
                reference,
                first_name = "Demo",
                last_name = "Shopper",
                email = "demouser@microsoft.com"
            }
        }));

    private static string SubscriptionResponse(string reference, string productHandle) =>
        JsonSerializer.Serialize(new
        {
            subscription = new
            {
                id = 781,
                state = "active",
                product_price_in_cents = productHandle == "stub-pro" ? 29900 : 2900,
                currency = "USD",
                next_assessment_at = "2027-01-15T12:00:00Z",
                reference,
                product = new
                {
                    handle = productHandle,
                    name = productHandle == "stub-pro" ? "Stub Pro" : "Stub Basic",
                    price_in_cents = productHandle == "stub-pro" ? 29900 : 2900,
                    interval = 1,
                    interval_unit = "month"
                }
            }
        });

    private static HttpResponseMessage Json(HttpStatusCode status, string content) => new(status)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    public sealed record CapturedRequest(HttpMethod Method, string Path, string Query, string? Body);
}
