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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class FakeMaxioHandler : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.test/gateway";
    public const string FamilyHandle = "test-subscriber-family";
    public const string ApiKey = "fake-integration-test-key";
    public const string Currency = "USD";
    public static readonly DateTimeOffset NextBillingDate = new(2030, 6, 12, 14, 35, 12, TimeSpan.FromHours(-4));
    public static readonly Plan Pro = new(513, "test-pro", "Test Pro", 3200, 1, "month");
    public static readonly Plan Basic = new(514, "test-basic", "Test Basic", 725, 14, "day");
    public static readonly Plan OutsideFamily = new(999, "other-family-plan", "Another Family's Plan", 9000, 1, "month");

    private static readonly Plan[] FamilyPlans = { Pro, Basic };
    private readonly List<Customer> _customers = new();
    private readonly List<Subscription> _subscriptions = new();
    private readonly object _sync = new();
    private readonly bool _holdFirstSubscriptionPost;
    private readonly bool _loseFirstSubscriptionResponse;
    private readonly TaskCompletionSource _firstSubscriptionPost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _releaseFirstSubscriptionPost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _subscriptionVisible;
    private int _requests;
    private int _customerPosts;
    private int _subscriptionPosts;

    public FakeMaxioHandler(bool holdFirstSubscriptionPost = false, bool loseFirstSubscriptionResponse = false)
    {
        _holdFirstSubscriptionPost = holdFirstSubscriptionPost;
        _loseFirstSubscriptionResponse = loseFirstSubscriptionResponse;
        _subscriptionVisible = !loseFirstSubscriptionResponse;
    }

    public int Requests => Volatile.Read(ref _requests);
    public int CustomerPosts => Volatile.Read(ref _customerPosts);
    public int SubscriptionPosts => Volatile.Read(ref _subscriptionPosts);
    public Task FirstSubscriptionPost => _firstSubscriptionPost.Task;

    public void ReleaseFirstSubscriptionPost() => _releaseFirstSubscriptionPost.TrySetResult();

    public void PublishSubscriptions()
    {
        lock (_sync)
        {
            _subscriptionVisible = true;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requests);
        var uri = request.RequestUri!;
        Assert.AreEqual("https://maxio.test", uri.GetLeftPart(UriPartial.Authority));
        StringAssert.StartsWith(uri.AbsolutePath, "/gateway/");
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.AreEqual(Convert.ToBase64String(Encoding.ASCII.GetBytes($"{ApiKey}:x")),
            request.Headers.Authorization?.Parameter);

        string path = Uri.UnescapeDataString(uri.AbsolutePath["/gateway/".Length..]);
        var query = QueryHelpers.ParseQuery(uri.Query);

        if (request.Method == HttpMethod.Get)
        {
            lock (_sync)
            {
                switch (path)
                {
                    case "site.json":
                        return Json(HttpStatusCode.OK, new { site = new { id = 847, currency = Currency, test = true } });
                    case $"product_families/handle:{FamilyHandle}/products.json":
                        Assert.AreEqual("1", query["page"].ToString());
                        Assert.AreEqual("200", query["per_page"].ToString());
                        return Json(HttpStatusCode.OK, FamilyPlans.Select(p => new { product = Product(p) }).ToArray());
                    case "customers/lookup.json":
                        var customer = _customers.Find(c => c.Reference == query["reference"].ToString());
                        return customer is null ? NotFound() : Json(HttpStatusCode.OK, CustomerEnvelope(customer));
                    case "subscriptions/lookup.json":
                        var subscription = _subscriptions.Find(s => s.Reference == query["reference"].ToString());
                        return !_subscriptionVisible || subscription is null
                            ? NotFound() : Json(HttpStatusCode.OK, SubscriptionEnvelope(subscription));
                }

                if (path.Split('/') is ["customers", var id, "subscriptions.json"] && int.TryParse(id, out int customerId))
                {
                    return _customers.Exists(c => c.Id == customerId)
                        ? Json(HttpStatusCode.OK, _subscriptions.Where(s => _subscriptionVisible && s.Customer.Id == customerId)
                            .Select(SubscriptionEnvelope).ToArray())
                        : NotFound();
                }
            }
        }

        if (request.Method == HttpMethod.Post && path == "customers.json")
        {
            Interlocked.Increment(ref _customerPosts);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var fields = json.RootElement.GetProperty("customer");
            string reference = RequiredString(fields, "reference");
            _ = RequiredString(fields, "first_name");
            _ = RequiredString(fields, "last_name");
            _ = RequiredString(fields, "email");

            lock (_sync)
            {
                var customer = new Customer(41000 + _customers.Count, reference);
                _customers.Add(customer);
                return Json(HttpStatusCode.Created, CustomerEnvelope(customer));
            }
        }

        if (request.Method == HttpMethod.Post && path == "subscriptions.json")
        {
            int attempt = Interlocked.Increment(ref _subscriptionPosts);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var fields = json.RootElement.GetProperty("subscription");
            string reference = RequiredString(fields, "reference");
            string handle = RequiredString(fields, "product_handle");
            Assert.AreEqual("remittance", RequiredString(fields, "payment_collection_method"));
            int customerId = fields.GetProperty("customer_id").GetInt32();
            if (attempt == 1)
            {
                _firstSubscriptionPost.TrySetResult();
                if (_holdFirstSubscriptionPost)
                {
                    await _releaseFirstSubscriptionPost.Task.WaitAsync(cancellationToken);
                }
            }

            lock (_sync)
            {
                // Maxio can sell products from other families. The Public API must enforce its own family boundary.
                var plan = FamilyPlans.Append(OutsideFamily).Single(p => p.Handle == handle);
                var subscription = new Subscription(85000 + _subscriptions.Count, reference,
                    _customers.Single(c => c.Id == customerId), plan);
                _subscriptions.Add(subscription);
                if (_loseFirstSubscriptionResponse && attempt == 1)
                {
                    // The write committed, but the caller cannot tell; lookups remain stale until the test publishes it.
                    throw new HttpRequestException("Simulated connection loss after committing the subscription");
                }

                return Json(HttpStatusCode.Created, SubscriptionEnvelope(subscription));
            }
        }

        throw new InvalidOperationException($"Unexpected Maxio request: {request.Method} {uri}");
    }

    private static string RequiredString(JsonElement fields, string name)
    {
        var value = fields.GetProperty(name).GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(value), $"Missing Maxio field '{name}'.");
        return value!;
    }

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = JsonContent.Create(body)
    };

    private static object Product(Plan plan) => new
    {
        id = plan.Id,
        name = plan.Name,
        handle = plan.Handle,
        price_in_cents = plan.PriceInCents,
        interval = plan.Interval,
        interval_unit = plan.IntervalUnit,
        archived_at = (string?)null,
        require_credit_card = false
    };

    private static object CustomerEnvelope(Customer customer) => new { customer = CustomerBody(customer) };

    private static object CustomerBody(Customer customer) => new { id = customer.Id, reference = customer.Reference };

    private static object SubscriptionEnvelope(Subscription subscription) => new
    {
        subscription = new
        {
            id = subscription.Id,
            reference = subscription.Reference,
            customer = CustomerBody(subscription.Customer),
            product = Product(subscription.Plan),
            product_price_in_cents = subscription.Plan.SubscriptionPriceInCents,
            state = "active",
            currency = Currency,
            next_assessment_at = NextBillingDate
        }
    };

    internal sealed record Plan(int Id, string Handle, string Name, int PriceInCents, int Interval, string IntervalUnit)
    {
        // A billed price can differ from the current product price in Maxio.
        public int SubscriptionPriceInCents => PriceInCents - 25;
    }

    private sealed record Customer(int Id, string Reference);
    private sealed record Subscription(int Id, string Reference, Customer Customer, Plan Plan);
}
