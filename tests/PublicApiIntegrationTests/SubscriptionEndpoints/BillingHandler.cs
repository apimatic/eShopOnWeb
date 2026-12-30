using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Exercise the generated serializer, authentication and error mapping at the transport boundary.
internal sealed class BillingHandler : HttpMessageHandler
{
    public int CustomerWrites;
    public int SubscriptionWrites;
    public int ProductReads;
    public string? CustomerReference;
    public string? SubscriptionReference;
    public string State = "active";
    public bool DropCustomerResponse;
    public bool DropSubscriptionResponse;
    public bool HideSubscription;
    public bool RejectSubscription;
    public bool RejectCustomer;
    public bool BlockWrites;
    public bool FailLookup;
    public bool Paginate;
    public bool MalformedResponse;
    public readonly TaskCompletionSource CreatingCustomer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource CreatingSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource ReleaseCustomer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource ReleaseSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static object Product(string handle, string family = "test-family", bool archived = false) => new
    {
        handle, name = "Test plan", price_in_cents = 3100, interval = 1, interval_unit = "month",
        archived_at = archived ? "2025-01-01T00:00:00Z" : null, product_family = new { handle = family }
    };

    private object Customer => new { id = 41, reference = CustomerReference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 83, reference = SubscriptionReference, customer = Customer, product = Product("monthly"),
            state = State, product_price_in_cents = 2500, currency = "USD",
            next_assessment_at = "2027-04-01T12:00:00Z"
        }
    };

    private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(data) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri.Host != "billing.invalid" || request.Headers.Authorization?.Scheme != "Basic")
            throw new InvalidOperationException("Unexpected host or missing authorization.");

        var query = QueryHelpers.ParseQuery(uri.Query);
        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", "/test/products.json"):
                Interlocked.Increment(ref ProductReads);
                if (MalformedResponse) return Json(new[] { new { missing = true } });
                if (Paginate && query["page"] == "1")
                    return Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"other-{i}", "other") }));
                return Json(new[]
                {
                    new { product = Product("monthly") },
                    new { product = Product("outside", "other") },
                    new { product = Product("retired", archived: true) }
                });
            case ("GET", "/test/customers/lookup.json"):
                if (FailLookup) return Json(new { error = "private details" }, HttpStatusCode.Unauthorized);
                return CustomerReference != null && query["reference"] == CustomerReference
                    ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
            case ("POST", "/test/customers.json"):
                Interlocked.Increment(ref CustomerWrites);
                CreatingCustomer.TrySetResult();
                if (BlockWrites) await ReleaseCustomer.Task.WaitAsync(ct);
                if (RejectCustomer) return Json(new { errors = new { } }, HttpStatusCode.UnprocessableEntity);
                var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                CustomerReference = customer.GetProperty("reference").GetString();
                if (DropCustomerResponse) throw new HttpRequestException("Connection lost after commit");
                return Json(new { customer = Customer }, HttpStatusCode.Created);
            case ("GET", "/test/customers/41/subscriptions.json"):
                return Json(SubscriptionReference == null || HideSubscription ? Array.Empty<object>() : new[] { Subscription });
            case ("POST", "/test/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionWrites);
                CreatingSubscription.TrySetResult();
                if (BlockWrites) await ReleaseSubscription.Task.WaitAsync(ct);
                if (RejectSubscription) return Json(new { errors = new[] { "private details" } }, HttpStatusCode.UnprocessableEntity);
                var sub = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                if (sub.GetProperty("product_handle").GetString() != "monthly" || sub.GetProperty("customer_id").GetInt32() != 41)
                    throw new InvalidOperationException("Wrong plan or owner.");
                SubscriptionReference = sub.GetProperty("reference").GetString();
                if (DropSubscriptionResponse) throw new HttpRequestException("Connection lost after commit");
                return Json(Subscription, HttpStatusCode.Created);
            default:
                throw new InvalidOperationException("Unexpected billing route.");
        }
    }
}
