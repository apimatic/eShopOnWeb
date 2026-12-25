using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed class MaxioHttpStub : HttpMessageHandler
{
    public const string ApiKey = "integration-test-key";
    public const string Subdomain = "billing-test";
    public const string Family = "test-memberships";
    public const string BaseUrl = "https://maxio-stub.invalid";
    public const string CustomerPath = "/customers.json";
    public const string CustomerLookupPath = "/customers/lookup.json";
    public const string SubscriptionPath = "/subscriptions.json";
    public const string SubscriptionLookupPath = "/subscriptions/lookup.json";
    public const string ProductsPath = "/product_families/handle:" + Family + "/products.json";
    public const int ProEnrollmentPrice = 2499;
    public static readonly DateTimeOffset NextBillingDate = new(2030, 5, 6, 7, 8, 9, TimeSpan.Zero);
    public static readonly Product Pro = new(101, "pro-membership", "Pro Membership", 2999, 1, "month");
    public static readonly Product Basic = new(102, "basic-membership", "Basic Membership", 1999, 14, "day");
    public static readonly Product Archived = new(103, "archived-membership", "Archived", 999, 1, "month", ArchivedAt: NextBillingDate);

    private readonly ConcurrentQueue<Call> _calls = new();
    private readonly ConcurrentDictionary<string, Customer> _customers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Subscription> _subscriptions = new(StringComparer.Ordinal);
    private int _customerId = 1000;
    private int _subscriptionId = 2000;

    public Call[] Calls => _calls.ToArray();
    public bool? SiteIsTest { get; init; } = true;
    public string? DropAfterCommitPath { get; init; }
    public bool HideDroppedSubscription { get; init; }
    public bool IncludeUnownedSubscriptionsInList { get; init; }
    public bool RepeatFullProductPage { get; init; }
    public string? PauseBeforeCommitPath { get; init; }
    public TaskCompletionSource<bool> WriteEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> ReleaseWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Capture the body while the SDK still owns it. Captured calls remain safe to read after disposal.
        var body = request.Content is null ? default :
            JsonSerializer.Deserialize<JsonElement>(await request.Content.ReadAsStringAsync(cancellationToken));
        var call = new Call(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), body);
        _calls.Enqueue(call);

        if (call.Uri.GetLeftPart(UriPartial.Authority) != BaseUrl)
        {
            throw new InvalidOperationException("The SDK did not use the configured stub origin.");
        }

        var response = await RespondAsync(call, cancellationToken);
        response.RequestMessage = request;
        return response;
    }

    private async Task<HttpResponseMessage> RespondAsync(Call call, CancellationToken cancellationToken)
    {
        if (call.Method == HttpMethod.Get)
        {
            switch (call.Path)
            {
                case "/site.json":
                    return Json(HttpStatusCode.OK, new { site = new { id = 88, subdomain = Subdomain, currency = "USD", test = SiteIsTest } });
                case ProductsPath:
                    var products = RepeatFullProductPage
                        ? Enumerable.Range(0, 20).Select(i => i == 0 ? Pro : new Product(300 + i, $"offer-{i}", $"Offer {i}", 599, 1, "month"))
                        : new[] { Pro, Basic, Archived, new Product(104, "card-required", "Requires a card", 1000, 1, "month", RequireCreditCard: true),
                            new Product(105, "foreign-plan", "Wrong family", 1000, 1, "month", FamilyHandle: "other-family"),
                            new Product(106, "unknown-card", "Unknown card requirement", 1000, 1, "month", RequireCreditCard: null) };
                    return Json(HttpStatusCode.OK, products.Select(product => new { product = product.ToWire() }).ToArray());
                case CustomerLookupPath:
                    return _customers.TryGetValue(call.Query("reference"), out var customer)
                        ? Json(HttpStatusCode.OK, new { customer = customer.ToWire() })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case SubscriptionLookupPath:
                    return !HideDroppedSubscription && _subscriptions.TryGetValue(call.Query("reference"), out var subscription)
                        ? Json(HttpStatusCode.OK, new { subscription = subscription.ToWire() })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var parts = call.Path.Split('/');
            if (parts.Length == 4 && parts[1] == "customers" && parts[3] == "subscriptions.json"
                && int.TryParse(parts[2], out var customerId))
            {
                var subscriptions = HideDroppedSubscription ? Enumerable.Empty<Subscription>() : _subscriptions.Values;
                var owned = subscriptions.Where(s => s.Customer.Id == customerId);
                if (IncludeUnownedSubscriptionsInList)
                {
                    // Simulate an unscoped provider response plus an unrelated subscription for the same customer.
                    var unrelated = new Subscription(9000, "not-managed-by-this-application", Pro,
                        _customers.Values.Single(c => c.Id == customerId));
                    owned = subscriptions.Append(unrelated);
                }
                return Json(HttpStatusCode.OK, owned.Select(s => new { subscription = s.ToWire() }).ToArray());
            }
        }

        if (call.Method == HttpMethod.Post && (call.Path == CustomerPath || call.Path == SubscriptionPath))
        {
            if (call.Path == PauseBeforeCommitPath)
            {
                WriteEntered.TrySetResult(true);
                await ReleaseWrite.Task.WaitAsync(cancellationToken);
            }

            if (call.Path == CustomerPath)
            {
                var reference = RequiredReference(call.Body.GetProperty("customer"));
                var customer = new Customer(Interlocked.Increment(ref _customerId), reference);
                _customers[reference] = customer;
                DropConnectionIfConfigured(call);
                return Json(HttpStatusCode.Created, new { customer = customer.ToWire() });
            }

            var payload = call.Body.GetProperty("subscription");
            var subscriptionReference = RequiredReference(payload);
            var handle = payload.GetProperty("product_handle").GetString();
            var customerId = payload.GetProperty("customer_id").GetInt32();
            var selectedProduct = new[] { Pro, Basic }.Single(p => p.Handle == handle);
            var subscriber = _customers.Values.Single(c => c.Id == customerId);
            var subscription = new Subscription(Interlocked.Increment(ref _subscriptionId), subscriptionReference, selectedProduct, subscriber);
            _subscriptions[subscriptionReference] = subscription;
            DropConnectionIfConfigured(call);
            return Json(HttpStatusCode.Created, new { subscription = subscription.ToWire() });
        }

        throw new InvalidOperationException($"Unexpected SDK request: {call.Method} {call.Path}");
    }

    private static HttpResponseMessage Json<T>(HttpStatusCode code, T value) => new(code) { Content = JsonContent.Create(value) };

    private static string RequiredReference(JsonElement payload) => payload.GetProperty("reference").GetString()
        ?? throw new InvalidOperationException("Expected a reference on the provider write.");

    private void DropConnectionIfConfigured(Call call)
    {
        if (call.Path == DropAfterCommitPath)
        {
            throw new HttpRequestException("Simulated connection reset after the provider committed the write.");
        }
    }

    public sealed record Call(HttpMethod Method, Uri Uri, string? Authorization, JsonElement Body)
    {
        public string Path => Uri.UnescapeDataString(Uri.AbsolutePath);
        public string Query(string name) => QueryHelpers.ParseQuery(Uri.Query)[name].ToString();
    }

    public sealed record Product(int Id, string Handle, string Name, int PriceInCents, int Interval, string IntervalUnit,
        string FamilyHandle = Family, DateTimeOffset? ArchivedAt = null, bool? RequireCreditCard = false)
    {
        public object ToWire() => new
        {
            id = Id, handle = Handle, name = Name, price_in_cents = PriceInCents,
            interval = Interval, interval_unit = IntervalUnit, archived_at = ArchivedAt,
            require_credit_card = RequireCreditCard, product_family = new { handle = FamilyHandle }
        };
    }

    private sealed record Customer(int Id, string Reference)
    {
        public object ToWire() => new { id = Id, reference = Reference };
    }

    private sealed record Subscription(int Id, string Reference, Product Product, Customer Customer)
    {
        public object ToWire() => new
        {
            id = Id, reference = Reference, customer = Customer.ToWire(), product = Product.ToWire(),
            currency = "USD", state = "active", next_assessment_at = NextBillingDate,
            product_price_in_cents = Product == Pro ? ProEnrollmentPrice : Product.PriceInCents
        };
    }
}
