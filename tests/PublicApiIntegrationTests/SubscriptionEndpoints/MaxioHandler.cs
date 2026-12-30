using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class MaxioHandler : HttpMessageHandler
{
    private string? _customerReference;
    private string? _subscriptionReference;
    public string? CustomerEmail { get; private set; }
    public int Requests;
    public int CustomerPosts;
    public int SubscriptionPosts;
    public bool CustomerConflict;
    public bool LoseSubscriptionResponse;
    public bool RejectSubscription;
    public bool WrongOwner;
    public bool FullFirstPage;
    public string State = "active";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Requests);
        var url = request.RequestUri!;
        Assert.AreEqual("billing.invalid", url.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.IsTrue(request.Headers.Authorization?.Parameter == Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")));
        if (request.Method == HttpMethod.Get)
        {
            switch (url.AbsolutePath)
            {
                case "/proxy/site.json":
                    return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                case "/proxy/product_families/handle:sample-family/products.json":
                    if (FullFirstPage && url.Query.Contains("page=1&"))
                    {
                        return Json(Enumerable.Repeat(Product("archived", archived: true), 200));
                    }
                    return Json(new[]
                    {
                        Product("starter"), Product("archived", archived: true), Product("needs-card", card: true),
                        Product("other-family", family: "unrelated")
                    });
                case "/proxy/customers/lookup.json":
                    return _customerReference != null && url.Query == $"?reference={_customerReference}"
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/proxy/customers/41/subscriptions.json":
                    return Json(_subscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
            }
        }
        Assert.AreEqual(HttpMethod.Post, request.Method);
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
        switch (url.AbsolutePath)
        {
            case "/proxy/customers.json":
                Interlocked.Increment(ref CustomerPosts);
                await Task.Delay(25, cancellationToken);
                var customer = body.GetProperty("customer");
                CustomerEmail = customer.GetProperty("email").GetString();
                _customerReference = customer.GetProperty("reference").GetString();
                Assert.IsFalse(string.IsNullOrEmpty(_customerReference));
                Assert.IsTrue(customer.TryGetProperty("first_name", out _) && customer.TryGetProperty("last_name", out _));
                return CustomerConflict
                    ? Json(new { errors = new { customer = "taken" } }, HttpStatusCode.UnprocessableEntity)
                    : Json(new { customer = Customer });
            case "/proxy/subscriptions.json":
                Interlocked.Increment(ref SubscriptionPosts);
                var subscription = body.GetProperty("subscription");
                Assert.AreEqual("starter", subscription.GetProperty("product_handle").GetString());
                Assert.AreEqual(41, subscription.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                if (RejectSubscription)
                {
                    return Json(new { errors = new[] { "private detail" } }, HttpStatusCode.UnprocessableEntity);
                }
                _subscriptionReference = subscription.GetProperty("reference").GetString();
                if (LoseSubscriptionResponse)
                {
                    throw new HttpRequestException("Lost response");
                }
                return Json(Subscription, HttpStatusCode.Created);
            default:
                throw new InvalidOperationException("Unexpected billing operation");
        }
    }

    private object Customer => new { id = 41, reference = _customerReference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 85, customer = WrongOwner ? new { id = 42, reference = "unrelated" } : Customer,
            reference = _subscriptionReference, product = Starter,
            state = State, currency = "EUR", product_price_in_cents = 3700,
            next_assessment_at = State == "active" ? "2030-01-15T00:00:00Z" : null
        }
    };

    private static object Starter => Plan("starter", "sample-family", false, false);

    private static object Product(string handle, string family = "sample-family", bool archived = false, bool card = false) =>
        new { product = Plan(handle, family, archived, card) };

    private static object Plan(string handle, string family, bool archived, bool card) =>
        new
        {
            handle, name = "Starter", price_in_cents = 4200, interval = 2, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived ? "2023-06-01T00:00:00Z" : null,
            require_credit_card = card
        };

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };
}
