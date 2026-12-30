using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Exercise the plugin's real HTTP serialization and error handling without contacting a billing site.
internal sealed class BillingHandler : HttpMessageHandler
{
    public ConcurrentQueue<Uri> Requests { get; } = new();
    public ConcurrentQueue<JsonElement> Customers { get; } = new();
    public ConcurrentQueue<JsonElement> Enrollments { get; } = new();
    public bool DropCustomerResponse { get; init; }
    public bool DropEnrollmentResponse { get; init; }
    public bool MalformedLookup { get; init; }
    public bool RejectEnrollment { get; set; }
    public bool FailFirstRead { get; init; }
    public bool ExtraPage { get; init; }
    public bool PendingFirstRead { get; init; }
    public bool LoseWrite { get; init; }
    public string State { get; set; } = "active";
    private int _subscriptionReads;
    private volatile string? _customerReference;
    private volatile bool _subscribed;

    private static object Product(string handle, string family = "fixture-family") => new
    {
        handle, name = "Example", price_in_cents = 1234, interval = 2, interval_unit = "month",
        product_family = new { handle = family }
    };

    private object Subscription(string state) => new
    {
        subscription = new
        {
            id = 81, state, customer = new { id = 42 }, product = Product("example"),
            product_price_in_cents = 1111, currency = "USD",
            next_assessment_at = state == "pending" ? null : "2030-05-02T00:00:00Z"
        }
    };

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Requests.Enqueue(uri);
        if (uri.Host != "billing.invalid" || request.Headers.Authorization?.Scheme != "Basic")
            throw new InvalidOperationException("Unexpected billing configuration.");

        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", "/fixture/products.json"):
                if (FailFirstRead && Requests.Count == 1)
                    return Json(new { }, HttpStatusCode.ServiceUnavailable);
                if (ExtraPage && !uri.Query.Contains("page=2&"))
                    return Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"other{i}", "different") }));
                return Json(new[]
                {
                    new { product = Product("example") },
                    new { product = Product("hidden", "different") }
                });

            case ("GET", "/fixture/customers/lookup.json"):
                if (MalformedLookup)
                    return Json(new { unexpected = "private" });
                if (_customerReference == null || !uri.Query.Contains("reference=" + _customerReference))
                    return Json(new { }, HttpStatusCode.NotFound);
                return Json(new { customer = new { id = 42, reference = _customerReference } });

            case ("POST", "/fixture/customers.json"):
                var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                Customers.Enqueue(customer);
                await Task.Delay(80, ct);
                _customerReference = customer.GetProperty("reference").GetString();
                if (DropCustomerResponse)
                    throw new HttpRequestException("Lost customer response");
                return Json(new { customer = new { id = 42, reference = _customerReference } }, HttpStatusCode.Created);

            case ("GET", "/fixture/customers/42/subscriptions.json"):
                if (!_subscribed)
                    return Json(Array.Empty<object>());
                var pending = PendingFirstRead && Interlocked.Increment(ref _subscriptionReads) == 1;
                return Json(new[] { Subscription(pending ? "pending" : State) });

            case ("POST", "/fixture/subscriptions.json"):
                Enrollments.Enqueue((await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription"));
                if (RejectEnrollment)
                    return Json(new { errors = new[] { "private provider detail" } }, HttpStatusCode.UnprocessableEntity);
                if (LoseWrite)
                    return Json(new { }, HttpStatusCode.ServiceUnavailable);
                await Task.Delay(80, ct);
                _subscribed = true;
                if (DropEnrollmentResponse)
                    throw new HttpRequestException("Lost enrollment response");
                return Json(Subscription(State), HttpStatusCode.Created);

            default:
                throw new InvalidOperationException("Unexpected billing operation.");
        }
    }
}
