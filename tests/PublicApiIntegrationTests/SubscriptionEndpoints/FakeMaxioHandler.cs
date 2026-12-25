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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class FakeMaxioHandler : HttpMessageHandler
{
    public const string BaseUrl = "https://billing.example.test/";
    public const string ApiKey = "fake-maxio-key";
    public const string ProductFamilyHandle = "shopper-plans";
    public const string Currency = "USD";
    public static readonly DateTimeOffset PeriodEnd = new(2029, 6, 3, 12, 34, 56, TimeSpan.Zero);
    public static readonly Plan Monthly = new(11, "monthly", "Monthly", "Billed monthly", 1250, "month", ProductFamilyHandle);
    public static readonly Plan Yearly = new(12, "yearly", "Yearly", "Billed yearly", 12000, "year", ProductFamilyHandle);
    public static readonly Plan Unrelated = new(13, "unrelated", "Other", "Not for shoppers", 2200, "month", "another-family");

    private static readonly Plan Archived = new(14, "archived", "Archived", "No longer sold", 1000, "month", ProductFamilyHandle, DateTimeOffset.UnixEpoch);
    private static readonly Plan[] Plans = { Monthly, Yearly, Unrelated, Archived };
    private static readonly string ExpectedBasicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
    private readonly object _sync = new();
    private readonly Dictionary<string, Customer> _customers = new();
    private readonly Dictionary<string, Subscription> _subscriptions = new();
    private int _requestCount;
    private int _customerPostCount;
    private int _subscriptionPostCount;

    public int RequestCount => Volatile.Read(ref _requestCount);
    public int CustomerPostCount => Volatile.Read(ref _customerPostCount);
    public int SubscriptionPostCount => Volatile.Read(ref _subscriptionPostCount);
    public bool LoseSubscriptionPost { get; set; }
    public bool CreatePendingSubscription { get; set; }
    public PostGate? SubscriptionPostGate { get; set; }

    public void ActivatePendingSubscription()
    {
        lock (_sync)
        {
            var subscription = _subscriptions.Values.Single(item => item.State == "pending");
            _subscriptions[subscription.Reference] = subscription with { State = "active" };
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _requestCount);
        var uri = request.RequestUri!;
        if (!new Uri(BaseUrl).IsBaseOf(uri))
            throw new InvalidOperationException("The test Maxio client must use the fake endpoint.");
        if (request.Headers.Authorization is not { Scheme: "Basic" } authorization ||
            authorization.Parameter != ExpectedBasicCredentials)
            throw new InvalidOperationException("The test Maxio client must use fake credentials.");

        var path = uri.AbsolutePath;
        var query = QueryHelpers.ParseQuery(uri.Query);
        if (request.Method == HttpMethod.Get)
        {
            lock (_sync)
            {
                if (path == "/site.json")
                    return Json(HttpStatusCode.OK, new { site = new { id = 17, currency = Currency, relationship_invoicing_enabled = true } });
                if (path == $"/product_families/handle:{ProductFamilyHandle}/products.json" &&
                    query.GetValueOrDefault("page") == "1" && query.GetValueOrDefault("per_page") == "200")
                    return Json(HttpStatusCode.OK, Plans.Where(plan => plan.Family == ProductFamilyHandle)
                        .Select(plan => new { product = plan.ToWire() }).ToArray());
                if (path.StartsWith("/products/handle/", StringComparison.Ordinal))
                {
                    var plan = Plans.SingleOrDefault(plan => path == $"/products/handle/{plan.Handle}.json");
                    return plan is null ? NotFound() : Json(HttpStatusCode.OK, new { product = plan.ToWire() });
                }

                var reference = query.GetValueOrDefault("reference").ToString();
                if (path == "/customers/lookup.json")
                    return _customers.TryGetValue(reference, out var customer)
                        ? Json(HttpStatusCode.OK, new { customer = customer.ToWire() }) : NotFound();
                if (path == "/subscriptions/lookup.json")
                    return _subscriptions.TryGetValue(reference, out var subscription)
                        ? Json(HttpStatusCode.OK, subscription.ToWire()) : NotFound();

                var owner = _customers.Values.SingleOrDefault(customer => path == $"/customers/{customer.Id}/subscriptions.json");
                if (owner is not null)
                    return Json(HttpStatusCode.OK, _subscriptions.Values.Where(subscription => subscription.Customer.Id == owner.Id)
                        .Select(subscription => subscription.ToWire()).ToArray());
            }
        }
        else if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            Interlocked.Increment(ref _customerPostCount);
            var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
            var reference = RequiredString(body, "reference");
            var email = RequiredString(body, "email");
            _ = RequiredString(body, "first_name");
            _ = RequiredString(body, "last_name");
            lock (_sync)
            {
                if (_customers.ContainsKey(reference))
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                var customer = new Customer(_customers.Count + 101, reference, email);
                _customers.Add(reference, customer);
                return Json(HttpStatusCode.Created, new { customer = customer.ToWire() });
            }
        }
        else if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var attempt = Interlocked.Increment(ref _subscriptionPostCount);
            var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
            var reference = RequiredString(body, "reference");
            var planHandle = RequiredString(body, "product_handle");
            var customerId = body.GetProperty("customer_id").GetInt64();
            if (RequiredString(body, "payment_collection_method") != "remittance")
                throw new InvalidOperationException("The fake Maxio site requires remittance.");
            if (attempt == 1 && SubscriptionPostGate is { } gate)
            {
                gate.Entered.TrySetResult();
                await gate.Release.Task.WaitAsync(cancellationToken);
            }
            if (LoseSubscriptionPost)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            lock (_sync)
            {
                if (_subscriptions.ContainsKey(reference))
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                var customer = _customers.Values.SingleOrDefault(customer => customer.Id == customerId);
                var plan = Plans.SingleOrDefault(plan => plan.Handle == planHandle);
                if (customer is null || plan is null)
                    return NotFound();
                var state = CreatePendingSubscription ? "pending" : "active";
                var subscription = new Subscription(_subscriptions.Count + 201, reference, customer, plan, state);
                _subscriptions.Add(reference, subscription);
                return Json(HttpStatusCode.Created, subscription.ToWire());
            }
        }

        return NotFound();
    }

    private static string RequiredString(JsonElement body, string name)
    {
        var value = body.GetProperty(name).GetString();
        return !string.IsNullOrWhiteSpace(value) ? value : throw new InvalidOperationException($"Missing Maxio field: {name}.");
    }

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };

    internal sealed record Plan(int Id, string Handle, string Name, string Description, int Price, string IntervalUnit,
        string Family, DateTimeOffset? ArchivedAt = null)
    {
        public int SubscriptionPrice => Price - 100; // The purchased price can differ from today's catalog price.

        public object ToWire() => new
        {
            id = Id,
            handle = Handle,
            name = Name,
            description = Description,
            price_in_cents = Price,
            interval = 1,
            interval_unit = IntervalUnit,
            archived_at = ArchivedAt,
            product_family = new { handle = Family }
        };
    }

    private sealed record Customer(int Id, string Reference, string Email)
    {
        public object ToWire() => new { id = Id, reference = Reference, email = Email };
    }

    private sealed record Subscription(int Id, string Reference, Customer Customer, Plan Plan, string State)
    {
        public object ToWire() => new
        {
            subscription = new
            {
                id = Id,
                reference = Reference,
                customer = Customer.ToWire(),
                product = Plan.ToWire(),
                product_price_in_cents = Plan.SubscriptionPrice,
                state = State,
                current_period_ends_at = PeriodEnd,
                currency = Currency
            }
        };
    }

    internal sealed class PostGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
