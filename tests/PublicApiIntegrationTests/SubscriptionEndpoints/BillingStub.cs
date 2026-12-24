using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// The real SDK builds, authenticates and parses the messages. Only the network is replaced.
internal sealed class BillingStub : HttpMessageHandler
{
    public int CustomerPosts;
    public int SubscriptionPosts;
    public int Pages;
    public bool RepeatPage;
    public bool HideSubscription;
    public bool WrongOwner;
    public bool Sandbox = true;
    public string? LoseReply;
    public string? HoldWrite;
    public string? CustomerEmail;
    public string? Collection;
    public string State = "active";
    public HttpResponseMessage? RejectSignup;
    public Func<HttpResponseMessage>? SiteFailure;
    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _customer;
    private string? _subscription;

    private static object Product(string handle, string family = "test-family", bool archived = false) => new
    {
        handle, name = "Monthly", price_in_cents = 1500, interval = 1, interval_unit = "month",
        product_family = new { handle = family }, archived_at = archived ? "2024-01-02T00:00:00Z" : null
    };

    private object Customer => new { id = 27, reference = _customer };
    private object Enrollment => new
    {
        subscription = new
        {
            id = 77, reference = _subscription, currency = "EUR", state = State,
            product_price_in_cents = 1400, product = Product("monthly"),
            next_assessment_at = "2030-03-01T12:00:00Z",
            customer = WrongOwner ? new { id = 38, reference = "another-user" } : Customer
        }
    };

    private static HttpResponseMessage Ok(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!;
        Assert.AreEqual("billing.invalid", url.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("stub-only:x")), request.Headers.Authorization?.Parameter);
        var query = QueryHelpers.ParseQuery(url.Query);
        switch (request.Method.Method, url.AbsolutePath)
        {
            case ("GET", "/prefix/site.json"):
                return SiteFailure?.Invoke() ?? Ok(new { site = new { test = Sandbox, currency = "EUR", relationship_invoicing_enabled = true } });
            case ("GET", "/prefix/products.json"):
                Interlocked.Increment(ref Pages);
                if (query["page"] == "1" || RepeatPage)
                    return Ok(Enumerable.Range(1, 200).Select(i => new { product = Product("other" + i, "private") }));
                return Ok(new[] { new { product = Product("monthly") }, new { product = Product("old", archived: true) } });
            case ("GET", "/prefix/customers/lookup.json"):
                return _customer != null && query["reference"] == _customer
                    ? Ok(new { customer = Customer }) : new(HttpStatusCode.NotFound);
            case ("GET", "/prefix/subscriptions/lookup.json"):
                return !HideSubscription && _subscription != null && query["reference"] == _subscription
                    ? Ok(Enrollment) : new(HttpStatusCode.NotFound);
            case ("GET", "/prefix/customers/27/subscriptions.json"):
                return Ok(_subscription == null || HideSubscription ? Array.Empty<object>() : new[] { Enrollment });
            case ("POST", "/prefix/customers.json"):
                Interlocked.Increment(ref CustomerPosts);
                var customer = await ReadBodyAsync(request, "customer", ct);
                CustomerEmail = customer.GetProperty("email").GetString();
                _customer = customer.GetProperty("reference").GetString();
                if (LoseReply == "customer") throw new HttpRequestException("connection reset");
                return Ok(new { customer = Customer });
            case ("POST", "/prefix/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionPosts);
                var subscription = await ReadBodyAsync(request, "subscription", ct);
                if (RejectSignup != null) return RejectSignup;
                Assert.AreEqual(27, subscription.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                Collection = subscription.GetProperty("payment_collection_method").GetString();
                _subscription = subscription.GetProperty("reference").GetString();
                if (LoseReply == "subscription") throw new HttpRequestException("connection reset");
                if (LoseReply == "malformed") return Ok(new { subscription = "broken" });
                return Ok(Enrollment);
            default: throw new AssertFailedException("Unexpected billing request");
        }
    }

    private async Task<JsonElement> ReadBodyAsync(HttpRequestMessage request, string resource, CancellationToken ct)
    {
        if (HoldWrite == resource)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(ct);
        }
        return (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty(resource);
    }
}
