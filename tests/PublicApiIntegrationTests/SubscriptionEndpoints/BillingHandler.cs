using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class BillingHandler : HttpMessageHandler
{
    public int Requests;
    public int CustomerPosts;
    public int SubscriptionPosts;
    public bool LookupFailure;
    public bool LoseWriteResponses;
    public bool RejectSubscription;
    public bool WrongOwner;
    public string State = "active";

    private string? _reference;
    private bool _subscribed;

    private static object Product(string handle, string family = "sample", bool archived = false, bool card = false) =>
        new
        {
            handle, name = "Annual", price_in_cents = 4575, interval = 12, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card,
            archived_at = archived ? "2025-01-01T00:00:00Z" : null
        };

    private object Customer => new { id = 87, reference = _reference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 91, customer = WrongOwner ? new { id = 88, reference = "someone-else" } : Customer,
            product = Product("annual"), currency = "EUR",
            product_price_in_cents = 4100, state = State, next_assessment_at = "2030-05-02T12:00:00-05:00"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref Requests);
        Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.IsTrue(request.Headers.Authorization?.Parameter ==
            Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")));

        var path = request.RequestUri.AbsolutePath;
        switch (request.Method.Method, path)
        {
            case ("GET", "/prefix/site.json"):
                return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
            case ("GET", "/prefix/product_families/handle:sample/products.json"):
                return Json(new[]
                {
                    new { product = Product("archived", archived: true) },
                    new { product = Product("card", card: true) },
                    new { product = Product("other", family: "different") },
                    new { product = Product("annual") }
                });
            case ("GET", "/prefix/customers/lookup.json"):
                if (LookupFailure)
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        { Content = new StringContent("private failure") };
                return _reference != null && request.RequestUri.Query == $"?reference={_reference}"
                    ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
            case ("POST", "/prefix/customers.json"):
                Interlocked.Increment(ref CustomerPosts);
                var customer = (await ReadAsync(request, token)).GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                await Task.Delay(30, token);
                _reference = customer.GetProperty("reference").GetString();
                return Created(new { customer = Customer });
            case ("GET", "/prefix/customers/87/subscriptions.json"):
                return Json(_subscribed ? new[] { Subscription } : Array.Empty<object>());
            case ("POST", "/prefix/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionPosts);
                var signup = (await ReadAsync(request, token)).GetProperty("subscription");
                Assert.AreEqual("annual", signup.GetProperty("product_handle").GetString());
                Assert.AreEqual(87, signup.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("reference").GetString()));
                if (RejectSubscription)
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                await Task.Delay(30, token);
                _subscribed = true;
                return Created(Subscription);
            default:
                throw new AssertFailedException("Unexpected billing request.");
        }
    }

    private static Task<JsonElement> ReadAsync(HttpRequestMessage request, CancellationToken token) =>
        request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);

    private HttpResponseMessage Created(object body) => LoseWriteResponses
        ? throw new HttpRequestException("Lost response")
        : Json(body, HttpStatusCode.Created);

    private static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = JsonContent.Create(body) };
}
