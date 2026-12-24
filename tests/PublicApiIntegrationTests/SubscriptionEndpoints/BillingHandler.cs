using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Exercise the real SDK serialization, URL resolution, and exception handling without a live key.
internal sealed class BillingHandler : HttpMessageHandler
{
    public int CustomerWrites;
    public int SubscriptionWrites;
    public string? CustomerEmail;
    public string? CustomerReference;
    public string? SubscriptionReference;
    public string State = "active";
    public bool LoseCustomerReply;
    public bool LoseSubscriptionReply;
    public bool MalformedLookup;
    public bool MalformedSignup;
    public bool WrongOwner;
    public bool RejectSignup;
    public bool HideSubscription;
    public int FullPages;
    public int CatalogPages;
    public int Requests;

    private static object Product(string handle, string family = "test-family", bool card = false, string? archived = null) => new
    {
        handle, name = "Monthly", price_in_cents = 1350, interval = 1, interval_unit = "month",
        product_family = new { handle = family }, require_credit_card = card, archived_at = archived
    };

    private object Customer => new { id = 42, reference = CustomerReference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 95, reference = SubscriptionReference, state = State, product = Product("offered"),
            customer = WrongOwner ? new { id = 43 } : Customer, currency = "CAD", product_price_in_cents = 1250,
            next_assessment_at = "2028-04-01T06:00:00Z"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Requests);
        var uri = request.RequestUri!;
        var query = QueryHelpers.ParseQuery(uri.Query);
        if (uri.Host != "billing.invalid" || request.Headers.Authorization?.Scheme != "Basic")
            throw new InvalidOperationException("Expected configured base URL and authentication.");

        switch (request.Method.Method, Uri.UnescapeDataString(uri.AbsolutePath))
        {
            case ("GET", "/test/product_families/handle:test-family/products.json"):
                Interlocked.Increment(ref CatalogPages);
                if (int.Parse(query["page"].ToString()) <= FullPages)
                    return Json(System.Linq.Enumerable.Repeat(new { product = Product("ignored", card: true) }, 200));
                return Json(new[]
                {
                    new { product = Product("offered") }, new { product = Product("other", "another-family") },
                    new { product = Product("archived", archived: "2023-01-01T00:00:00Z") },
                    new { product = Product("card-only", card: true) }
                });
            case ("GET", "/test/customers/lookup.json"):
                if (MalformedLookup) return Json(new { unexpected = true });
                return CustomerReference != null && query["reference"] == CustomerReference
                    ? Json(new { customer = Customer }) : Missing();
            case ("POST", "/test/customers.json"):
                Interlocked.Increment(ref CustomerWrites);
                var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                CustomerEmail = customer.GetProperty("email").GetString();
                await Task.Delay(50, ct);
                CustomerReference = customer.GetProperty("reference").GetString();
                if (LoseCustomerReply) throw new HttpRequestException("Lost customer reply");
                return Json(new { customer = Customer });
            case ("GET", "/test/subscriptions/lookup.json"):
                return !HideSubscription && SubscriptionReference != null && query["reference"] == SubscriptionReference
                    ? Json(Subscription) : Missing();
            case ("POST", "/test/subscriptions.json"):
                Interlocked.Increment(ref SubscriptionWrites);
                var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                if (subscription.GetProperty("customer_id").GetInt32() != 42 ||
                    subscription.GetProperty("product_handle").GetString() != "offered" ||
                    subscription.GetProperty("payment_collection_method").GetString() != "remittance")
                    throw new InvalidOperationException("Unexpected enrollment payload.");
                if (RejectSignup) return Json(new { errors = new[] { "private provider detail" } }, HttpStatusCode.UnprocessableEntity);
                await Task.Delay(50, ct);
                SubscriptionReference = subscription.GetProperty("reference").GetString();
                if (LoseSubscriptionReply) throw new HttpRequestException("Lost subscription reply");
                if (MalformedSignup) return Json(new { subscription = "unreadable" });
                return Json(Subscription);
            case ("GET", "/test/customers/42/subscriptions.json"):
                return Json(SubscriptionReference == null ? Array.Empty<object>() : new[] { Subscription });
            default:
                throw new InvalidOperationException("Unexpected provider request.");
        }
    }

    private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };
}
