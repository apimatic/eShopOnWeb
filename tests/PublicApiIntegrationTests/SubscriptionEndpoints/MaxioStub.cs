using System;
using System.Collections.Concurrent;
using System.Globalization;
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

internal sealed class MaxioStub : HttpMessageHandler
{
    internal const string PlanHandle = "monthly-membership";
    internal const string PlanName = "Monthly Membership";
    internal const string Currency = "CAD";
    internal const int Price = 1200;
    internal static readonly DateTimeOffset PeriodEnd = new(2030, 2, 1, 12, 0, 0, TimeSpan.Zero);
    internal static readonly DateTimeOffset NextAssessment = PeriodEnd.AddDays(2);

    private readonly ConcurrentDictionary<string, Customer> _customers = new();
    private readonly ConcurrentDictionary<string, Subscription> _visibleSubscriptions = new();
    private long _customerId = 100;
    private long _subscriptionId = 200;

    internal ConcurrentQueue<(HttpMethod Method, string Path)> Requests { get; } = new();
    internal ConcurrentQueue<Subscription> SubscriptionPosts { get; } = new();
    internal Func<Subscription, CancellationToken, Task<HttpResponseMessage>>? OnCreateSubscription { get; set; }

    internal HttpResponseMessage Publish(Subscription subscription)
    {
        _visibleSubscriptions[subscription.Reference] = subscription;
        return Json(HttpStatusCode.Created, SubscriptionEnvelope(subscription));
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        Requests.Enqueue((request.Method, path));
        Assert.AreEqual("https://billing.example.invalid", uri.GetLeftPart(UriPartial.Authority));
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{BillingApiFactory.ProviderKey}:x")),
            request.Headers.Authorization?.Parameter);
        var query = QueryHelpers.ParseQuery(uri.Query);

        if (request.Method == HttpMethod.Get)
        {
            switch (path)
            {
                case $"/override/product_families/handle:{BillingApiFactory.Family}/products.json":
                    Assert.AreEqual("false", query["include_archived"].ToString());
                    return Json(HttpStatusCode.OK, new[]
                    {
                        Product(),
                        Product("archived", archivedAt: "2025-01-01T00:00:00Z"),
                        Product("requires-card", requiresCard: true),
                        Product("requires-shipping", requiresShipping: true)
                    });
                case "/override/site.json":
                    return Json(HttpStatusCode.OK, new { site = new { currency = Currency } });
                case "/override/customers/lookup.json":
                    return _customers.TryGetValue(query["reference"].ToString(), out var customer)
                        ? Json(HttpStatusCode.OK, new { customer = CustomerWire(customer) }) : NotFound();
                case "/override/subscriptions/lookup.json":
                    return _visibleSubscriptions.TryGetValue(query["reference"].ToString(), out var subscription)
                        ? Json(HttpStatusCode.OK, SubscriptionEnvelope(subscription)) : NotFound();
            }

            var customerForList = _customers.Values.SingleOrDefault(c =>
                path == $"/override/customers/{c.Id.ToString(CultureInfo.InvariantCulture)}/subscriptions.json");
            if (customerForList is not null)
            {
                return Json(HttpStatusCode.OK, _visibleSubscriptions.Values
                    .Where(s => s.Customer.Id == customerForList.Id).Select(SubscriptionEnvelope).ToArray());
            }
        }
        else if (request.Method == HttpMethod.Post && request.Content is not null)
        {
            using var document = await request.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken);
            if (path == "/override/customers.json")
            {
                var body = document!.RootElement.GetProperty("customer");
                var email = body.GetProperty("email").GetString()!;
                Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("first_name").GetString()));
                Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("last_name").GetString()));
                var reference = RequiredReference(body);
                var customer = new Customer(Interlocked.Increment(ref _customerId), reference, email);
                Assert.IsTrue(_customers.TryAdd(reference, customer), "Customer POST repeated for the same reference.");
                return Json(HttpStatusCode.OK, new { customer = CustomerWire(customer) });
            }

            if (path == "/override/subscriptions.json")
            {
                var body = document!.RootElement.GetProperty("subscription");
                Assert.AreEqual(PlanHandle, body.GetProperty("product_handle").GetString());
                Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                var customerId = body.GetProperty("customer_id").GetInt64();
                var customer = _customers.Values.Single(c => c.Id == customerId);
                var subscription = new Subscription(Interlocked.Increment(ref _subscriptionId), RequiredReference(body), customer);
                SubscriptionPosts.Enqueue(subscription);
                return OnCreateSubscription is { } create
                    ? await create(subscription, cancellationToken)
                    : Publish(subscription);
            }
        }

        Assert.Fail($"Unexpected Maxio request: {request.Method} {uri}");
        return new HttpResponseMessage(HttpStatusCode.BadRequest);
    }

    // Wire envelopes and snake_case field names come from the local Maxio OpenAPI schemas.
    private static object Product(string handle = PlanHandle, string? archivedAt = null,
        bool requiresCard = false, bool requiresShipping = false) => new
    {
        product = ProductWire(handle, archivedAt, requiresCard, requiresShipping)
    };

    private static object ProductWire(string handle = PlanHandle, string? archivedAt = null,
        bool requiresCard = false, bool requiresShipping = false) => new
    {
        handle,
        name = handle == PlanHandle ? PlanName : handle,
        price_in_cents = Price,
        interval = 1,
        interval_unit = "month",
        archived_at = archivedAt,
        require_credit_card = requiresCard,
        require_shipping_address = requiresShipping
    };

    private static object CustomerWire(Customer customer) => new
    {
        id = customer.Id,
        reference = customer.Reference,
        email = customer.Email
    };

    private static object SubscriptionEnvelope(Subscription subscription) => new
    {
        subscription = new
        {
            id = subscription.Id,
            reference = subscription.Reference,
            state = "active",
            product_price_in_cents = Price,
            currency = Currency,
            next_assessment_at = NextAssessment,
            current_period_ends_at = subscription.PeriodEnd,
            customer = CustomerWire(subscription.Customer),
            product = ProductWire()
        }
    };

    private static string RequiredReference(JsonElement body)
    {
        var reference = body.GetProperty("reference").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(reference));
        return reference!;
    }

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = JsonContent.Create(body, body.GetType())
    };

    internal sealed record Customer(long Id, string Reference, string Email);
    internal sealed record Subscription(long Id, string Reference, Customer Customer)
    {
        public DateTimeOffset? PeriodEnd { get; init; } = MaxioStub.PeriodEnd;
    }
}
