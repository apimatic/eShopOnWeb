using System;
using System.Collections.Generic;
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

// Emulate only the documented Maxio operations used by PublicApi. Any other
// request fails the test, and no test can send a request to a billing site.
internal sealed class MaxioHandler : HttpMessageHandler
{
    private readonly List<object> _subscriptions = new();
    private string? _reference;
    public int CustomerPosts { get; private set; }
    public int SubscriptionPosts { get; private set; }
    public bool RejectSignup { get; set; }
    public bool LoseSignupResponse { get; set; }
    public bool RaceCreatingCustomer { get; set; }
    public bool RaceCreatingSubscription { get; set; }
    public bool Paginate { get; set; }
    public bool ReturnWrongCustomer { get; set; }
    public string State { get; set; } = "active";
    public HttpStatusCode? Failure { get; set; }

    private object Customer => new { id = 456, reference = _reference };

    private static object Product(string handle, string family = "sample", bool card = false, string? archived = null) =>
        new
        {
            handle, name = "Test plan", price_in_cents = 4200, interval = 2, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card, archived_at = archived
        };

    private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(data) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        Assert.AreEqual("https://billing.invalid", uri.GetLeftPart(UriPartial.Authority));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")),
            request.Headers.Authorization?.ToString());
        Assert.AreEqual("application/json", request.Headers.Accept.ToString());
        if (Failure.HasValue)
            return Json(new { errors = new[] { "private billing details" } }, Failure.Value);

        switch ((request.Method.Method, uri.AbsolutePath))
        {
            case ("GET", "/prefix/site.json"):
                return Json(new { site = new { currency = "CAD", relationship_invoicing_enabled = true } });
            case ("GET", "/prefix/product_families/handle:sample/products.json"):
                if (Paginate && uri.Query == "?page=1&per_page=200")
                    return Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"legacy-{i}", card: true) }));
                Assert.AreEqual(Paginate ? "?page=2&per_page=200" : "?page=1&per_page=200", uri.Query);
                return Json(new[]
                {
                    new { product = Product("monthly") },
                    new { product = Product("other", family: "elsewhere") },
                    new { product = Product("card", card: true) },
                    new { product = Product("archived", archived: "2025-01-01T00:00:00Z") }
                });
            case ("GET", "/prefix/customers/lookup.json"):
                if (_reference == null || uri.Query != "?reference=" + _reference)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                return Json(new { customer = Customer });
            case ("POST", "/prefix/customers.json"):
                CustomerPosts++;
                var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
                Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(_reference!.StartsWith("eshop-", StringComparison.Ordinal));
                if (RaceCreatingCustomer)
                    return Json(new { errors = new { customer = "reference taken" } }, HttpStatusCode.UnprocessableEntity);
                return Json(new { customer = Customer });
            case ("GET", "/prefix/customers/456/subscriptions.json"):
                return Json(_subscriptions.ConvertAll(p => new { subscription = Subscription(p) }));
            case ("POST", "/prefix/subscriptions.json"):
                SubscriptionPosts++;
                var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                Assert.AreEqual(456, subscription.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(subscription.GetProperty("reference").GetString()));
                if (RejectSignup)
                    return Json(new { errors = new[] { "private billing details" } }, HttpStatusCode.UnprocessableEntity);

                await Task.Delay(40, ct);
                var product = Product("monthly");
                _subscriptions.Add(product);
                if (RaceCreatingSubscription)
                    return Json(new { errors = new[] { "reference taken" } }, HttpStatusCode.UnprocessableEntity);
                if (LoseSignupResponse)
                    throw new HttpRequestException("private billing details");
                return Json(new { subscription = Subscription(product) }, HttpStatusCode.Created);
            default:
                throw new AssertFailedException("Unexpected Maxio request " + uri);
        }
    }

    private object Subscription(object product) => new
    {
        id = 789, state = State, product, product_price_in_cents = 3500, currency = "CAD",
        customer = ReturnWrongCustomer ? new { id = 105, reference = "unrelated" } : Customer,
        next_assessment_at = "2027-02-12T01:00:00-05:00"
    };
}
