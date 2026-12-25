using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class FakeMaxioHandler(
    bool overlapSubscriptionWrites = false,
    HttpStatusCode? firstSubscriptionError = null,
    int? pendingLookupsBeforeActive = null) : HttpMessageHandler
{
    public const string BaseUrl = "https://maxio.example.test/";
    public const string FamilyHandle = "test-memberships";
    public const string PrimaryPlan = "starter-monthly";
    public const string AlternatePlan = "alternate-yearly";
    public const string ProviderErrorDetail = "upstream-only error detail";

    private const int FamilyId = 51;
    private const string ProductPrefix = "/products/handle/";
    private static readonly DateTimeOffset BillingDate = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Dictionary<string, object> Products = new()
    {
        [AlternatePlan] = Product(AlternatePlan, "Yearly Membership", 9000, interval: 12),
        ["archived"] = Product("archived", "Archived", 1200, archived: true),
        ["other-family"] = Product("other-family", "Other Family", 1200, family: "unrelated"),
        ["card-required"] = Product("card-required", "Card Required", 1200, card: true),
        ["billing-address-required"] = Product("billing-address-required", "Billing Address Required", 1200, billingAddress: true),
        ["shipping-address-required"] = Product("shipping-address-required", "Shipping Address Required", 1200, shippingAddress: true),
        ["unpriced"] = Product("unpriced", "Unpriced", null),
        ["unsupported-interval"] = Product("unsupported-interval", "Unsupported Interval", 1200, intervalUnit: "year"),
        [PrimaryPlan] = Product(PrimaryPlan, "Monthly Membership", 1200)
    };

    private readonly object _lock = new();
    private readonly TaskCompletionSource _overlappingWrites = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, Customer> _customers = new();
    private readonly Dictionary<Guid, Subscription> _subscriptions = new();
    private readonly List<SubscriptionAttempt> _attempts = new();
    private int _requestCount;

    public int RequestCount => Volatile.Read(ref _requestCount);

    public SubscriptionAttempt[] Attempts
    {
        get { lock (_lock) return _attempts.ToArray(); }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);
        var uri = request.RequestUri!;
        if (uri.GetLeftPart(UriPartial.Authority) + "/" != BaseUrl)
            throw new InvalidOperationException("The Maxio test client must use the fake base URL.");

        if (request.Method == HttpMethod.Get)
        {
            lock (_lock)
                return Get(uri);
        }

        if (request.Method == HttpMethod.Post && request.Content is not null)
        {
            using var body = await JsonDocument.ParseAsync(await request.Content.ReadAsStreamAsync(cancellationToken),
                cancellationToken: cancellationToken);
            if (uri.AbsolutePath == "/customers.json")
                return CreateCustomer(body.RootElement.GetProperty("customer"));
            if (uri.AbsolutePath == "/subscriptions.json")
                return await CreateSubscriptionAsync(body.RootElement, cancellationToken);
        }

        throw new InvalidOperationException("Unexpected Maxio request in the integration test.");
    }

    private HttpResponseMessage Get(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (path == "/site.json")
            return Json(new { site = new { id = 42, currency = "USD", test = true, relationship_invoicing_enabled = false } });
        if (path == "/product_families.json")
            return Json(new[]
            {
                new { product_family = new { id = 50, handle = "unrelated" } },
                new { product_family = new { id = FamilyId, handle = FamilyHandle } }
            });
        if (path == $"/product_families/{FamilyId}/products.json")
            return Json(Products.Values.Select(product => new { product }).ToArray());
        if (path.StartsWith(ProductPrefix, StringComparison.Ordinal) && path.EndsWith(".json", StringComparison.Ordinal))
            return Products.TryGetValue(path[ProductPrefix.Length..^5], out var product)
                ? Json(new { product }) : new(HttpStatusCode.NotFound);
        if (path == "/customers/lookup.json")
            return _customers.TryGetValue(Reference(uri), out var customer)
                ? Json(new { customer = CustomerPayload(customer) }) : new(HttpStatusCode.NotFound);
        if (path == "/subscriptions/lookup.json")
        {
            var reference = Reference(uri);
            var subscription = _subscriptions.Values.SingleOrDefault(s => s.Attempt.Reference == reference);
            if (subscription is null)
                return new(HttpStatusCode.NotFound);

            subscription.SuccessfulLookups++;
            return Json(SubscriptionEnvelope(subscription));
        }
        if (path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = long.Parse(uri.Segments[2].TrimEnd('/'), CultureInfo.InvariantCulture);
            return Json(_subscriptions.Values.Where(s => s.Attempt.CustomerId == customerId).Select(SubscriptionEnvelope).ToArray());
        }

        throw new InvalidOperationException("Unexpected Maxio GET in the integration test.");
    }

    private HttpResponseMessage CreateCustomer(JsonElement body)
    {
        var reference = body.GetProperty("reference").GetString()!;
        lock (_lock)
        {
            // Concurrent requests may both miss the initial customer lookup.
            if (_customers.ContainsKey(reference))
                return Error(HttpStatusCode.UnprocessableEntity);

            var customer = new Customer(1001 + _customers.Count, reference);
            _customers.Add(reference, customer);
            return Json(new { customer = CustomerPayload(customer) }, HttpStatusCode.Created);
        }
    }

    private async Task<HttpResponseMessage> CreateSubscriptionAsync(JsonElement body, CancellationToken cancellationToken)
    {
        var subscription = body.GetProperty("subscription");
        var attempt = new SubscriptionAttempt(body.GetProperty("uniqueness_token").GetGuid(),
            subscription.GetProperty("reference").GetString()!, subscription.GetProperty("customer_id").GetInt64(),
            subscription.GetProperty("product_handle").GetString()!, subscription.GetProperty("payment_collection_method").GetString()!);
        int attemptNumber;
        lock (_lock)
        {
            _attempts.Add(attempt);
            attemptNumber = _attempts.Count;
        }

        if (overlapSubscriptionWrites && attemptNumber <= 2)
        {
            // Neither request can finish the write until both have passed the reference lookup.
            if (attemptNumber == 2)
                _overlappingWrites.SetResult();
            await _overlappingWrites.Task.WaitAsync(cancellationToken);
        }

        lock (_lock)
        {
            if (attemptNumber == 1 && firstSubscriptionError is { } error)
                return Error(error);
            if (_subscriptions.ContainsKey(attempt.Token))
                return Error(HttpStatusCode.Conflict);

            var created = new Subscription(2001 + _subscriptions.Count, attempt);
            _subscriptions.Add(attempt.Token, created);
            return Json(SubscriptionEnvelope(created), HttpStatusCode.Created);
        }
    }

    private static string Reference(Uri uri) => QueryHelpers.ParseQuery(uri.Query)["reference"].Single()!;

    private static object Product(string handle, string name, long? price, int interval = 1, string intervalUnit = "month",
        string family = FamilyHandle, bool archived = false, bool card = false, bool billingAddress = false, bool shippingAddress = false) => new
    {
        handle,
        name,
        description = name + " description",
        price_in_cents = price,
        interval,
        interval_unit = intervalUnit,
        archived_at = archived ? BillingDate : (DateTimeOffset?)null,
        product_family = new { handle = family },
        require_credit_card = card,
        require_billing_address = billingAddress,
        require_shipping_address = shippingAddress
    };

    private static object CustomerPayload(Customer customer) => new { id = customer.Id, reference = customer.Reference };

    private object SubscriptionEnvelope(Subscription subscription) => new
    {
        subscription = new
        {
            id = subscription.Id,
            reference = subscription.Attempt.Reference,
            state = pendingLookupsBeforeActive is { } count && subscription.SuccessfulLookups <= count ? "pending" : "active",
            currency = "USD",
            product_price_in_cents = subscription.Attempt.PlanHandle == PrimaryPlan ? 1200 : 9000,
            next_assessment_at = BillingDate,
            product = Products[subscription.Attempt.PlanHandle],
            customer = CustomerPayload(_customers.Values.Single(c => c.Id == subscription.Attempt.CustomerId))
        }
    };

    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };

    private static HttpResponseMessage Error(HttpStatusCode status) => Json(new { errors = new[] { ProviderErrorDetail } }, status);

    private sealed record Customer(long Id, string Reference);
    private sealed record Subscription(long Id, SubscriptionAttempt Attempt)
    {
        public int SuccessfulLookups { get; set; }
    }
    public sealed record SubscriptionAttempt(Guid Token, string Reference, long CustomerId, string PlanHandle, string CollectionMethod);
}
