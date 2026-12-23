using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.WebUtilities;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

// Stub only the HTTP transport. The generated SDK still builds requests and parses every response.
internal sealed class BillingHandler : HttpMessageHandler
{
    public int Calls;
    public int CustomerWrites;
    public int SubscriptionWrites;
    public string? Email;
    public string? Collection;
    public int CustomerId;
    public string State = "active";
    public bool DelayWrites;
    public bool DropResponses;
    public bool MalformedLookup;
    public bool HideSubscription;
    public bool FullFirstPage;
    public HttpStatusCode? SubscriptionError;

    private string? _customer;
    private string? _subscription;

    private static object Product(string handle, string family = "books", bool archived = false, bool card = false) =>
        new
        {
            handle, name = "Reader", price_in_cents = 4075, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card,
            archived_at = archived ? "2022-01-01T00:00:00Z" : null
        };

    private object Customer => new { customer = new { id = 42, reference = _customer } };

    private object Subscription => new
    {
        subscription = new
        {
            id = 57, customer = new { id = 42 }, product = Product("reader"),
            reference = _subscription, currency = "USD", state = State,
            next_assessment_at = "2030-03-01T12:30:00Z"
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Interlocked.Increment(ref Calls);
        var uri = request.RequestUri!;
        if (uri.Host != "billing.invalid" || request.Headers.Authorization?.Scheme != "Basic")
            throw new InvalidOperationException("Expected the configured server and credentials.");

        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        if (request.Method == HttpMethod.Get)
        {
            if (path == "/test/product_families/handle:books/products.json")
            {
                if (FullFirstPage && QueryHelpers.ParseQuery(uri.Query)["page"] == "1")
                    return Json(Array.ConvertAll(new int[200], _ => new { product = Product("old", archived: true) }));
                return Json(new[]
                {
                    new { product = Product("reader") }, new { product = Product("other", "elsewhere") },
                    new { product = Product("archived", archived: true) },
                    new { product = Product("card-required", card: true) }
                });
            }

            if (path == "/test/customers/lookup.json")
            {
                if (MalformedLookup) return Json(new { unexpected = "data" });
                var reference = QueryHelpers.ParseQuery(uri.Query)["reference"].ToString();
                return _customer == reference ? Json(Customer) : Json(new { }, HttpStatusCode.NotFound);
            }

            if (path == "/test/customers/42/subscriptions.json")
                return Json(HideSubscription || _subscription == null ? Array.Empty<object>() : new[] { Subscription });
        }

        if (request.Method == HttpMethod.Post)
        {
            if (DelayWrites) await Task.Delay(100, token);
            var json = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            if (path == "/test/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                var customer = json.GetProperty("customer");
                Email = customer.GetProperty("email").GetString();
                _customer = customer.GetProperty("reference").GetString();
                if (DropResponses) throw new HttpRequestException();
                return Json(Customer, HttpStatusCode.Created);
            }
            if (path == "/test/subscriptions.json")
            {
                Interlocked.Increment(ref SubscriptionWrites);
                if (SubscriptionError.HasValue)
                    return Json(new { errors = new[] { "private details" } }, SubscriptionError.Value);

                var subscription = json.GetProperty("subscription");
                Collection = subscription.GetProperty("payment_collection_method").GetString();
                CustomerId = subscription.GetProperty("customer_id").GetInt32();
                _subscription = subscription.GetProperty("reference").GetString();
                if (DropResponses) throw new HttpRequestException();
                return Json(Subscription, HttpStatusCode.Created);
            }
        }
        throw new InvalidOperationException("Unexpected billing request.");
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };
}
