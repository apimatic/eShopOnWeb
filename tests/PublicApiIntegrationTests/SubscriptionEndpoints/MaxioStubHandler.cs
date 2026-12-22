using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// HttpClient stub seam for the Maxio Advanced Billing SDK client (per dotnet-testing):
/// every request the SDK sends is recorded and answered by the test's responder — no real
/// network calls. Request bodies are buffered while still readable.
/// </summary>
public sealed class MaxioStubHandler : HttpMessageHandler
{
    private Func<HttpRequestMessage, string?, HttpResponseMessage> _responder =
        (_, _) => throw new InvalidOperationException("No responder configured for this request.");

    public Func<HttpRequestMessage, string?, HttpResponseMessage> Responder
    {
        get => _responder;
        set => _responder = value;
    }

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<string?> Bodies { get; } = new();

    public string? LastBody => Bodies.Count == 0 ? null : Bodies[^1];

    public HttpRequestMessage? LastRequest => Requests.Count == 0 ? null : Requests[^1];

    public int CountCalls(Func<HttpRequestMessage, bool> predicate) => Requests.Count(predicate);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().Result);
        var response = _responder(request, Bodies[^1]);
        response.RequestMessage = request;
        return Task.FromResult(response);
    }

    public static HttpResponseMessage Json(HttpStatusCode code, string json) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Empty(HttpStatusCode code) =>
        new(code) { Content = new StringContent(string.Empty, Encoding.UTF8, "application/json") };
}

/// <summary>Route predicates over the in-scope Maxio operations (routes grounded in the SDK map).</summary>
public static class MaxioRoutes
{
    public static bool IsFamilyProducts(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/products.json");

    public static bool IsCustomerLookup(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/customers/lookup");

    public static bool IsCustomerCreate(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/customers.json");

    public static bool IsCustomerSubscriptions(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/customers/")
        && r.RequestUri.AbsolutePath.EndsWith("/subscriptions.json");

    public static bool IsSubscriptionCreate(HttpRequestMessage r) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json");

    public static bool IsSubscriptionLookup(HttpRequestMessage r) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains("/subscriptions/lookup");
}

/// <summary>Provider-shaped JSON fixtures using the SDK's wire names.</summary>
public static class MaxioFixtures
{
    public const string TwoPlans =
        """
        [{"product":{"id":7126957,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month","initial_charge_in_cents":0,"require_credit_card":false,"taxable":false}},
         {"product":{"id":7126958,"name":"Basic Plan","handle":"basic-plan","price_in_cents":2900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}}]
        """;

    public static string ProductsPage(int count, int startId = 1)
    {
        var items = Enumerable.Range(0, count).Select(i =>
            $"{{\"product\":{{\"id\":{startId + i},\"name\":\"Plan {startId + i}\",\"handle\":\"plan-{startId + i}\",\"price_in_cents\":{1000 + i},\"interval\":1,\"interval_unit\":\"month\"}}}}");
        return "[" + string.Join(",", items) + "]";
    }

    public static string Customer(int id, string reference) =>
        $"{{\"customer\":{{\"id\":{id},\"reference\":\"{reference}\",\"email\":\"{reference}\",\"first_name\":\"{reference}\",\"last_name\":\"Subscriber\"}}}}";

    public static string Subscription(int id, string reference, string handle, string name, long priceInCents,
        bool includeNextBillingAt = true) =>
        "{\"subscription\":{" +
        $"\"id\":{id},\"state\":\"active\",\"reference\":\"{reference}\"," +
        "\"created_at\":\"2026-12-22T10:00:00Z\"," +
        "\"current_period_ends_at\":\"2027-01-22T10:00:00Z\"," +
        (includeNextBillingAt ? "\"next_billing_at\":\"2027-01-22T10:00:00Z\"," : string.Empty) +
        $"\"product_price_in_cents\":{priceInCents}," +
        "\"product\":{\"id\":1,\"name\":\"" + name + "\",\"handle\":\"" + handle + "\"}}}";
}