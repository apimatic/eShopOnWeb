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

internal class BillingHandler : HttpMessageHandler
{
    public string? CustomerReference { get; private set; }
    public int CustomersCreated { get; private set; }
    public int SubscriptionsCreated { get; private set; }
    public int Requests { get; private set; }
    public string State { get; set; } = "active";
    public HttpStatusCode? Failure { get; set; }
    public bool ConflictOnCreate { get; set; }
    public bool LoseCreateResponse { get; set; }
    public HttpStatusCode? RejectCreate { get; set; }
    public bool WrongCustomer { get; set; }

    private object Customer => new { id = 37, reference = CustomerReference };
    private static object Product(string handle, string family = "demo-family", bool card = false, string? archived = null) =>
        new
        {
            handle, name = "Example plan", price_in_cents = 1234, interval = 3, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card, archived_at = archived
        };

    private object Subscription => new
    {
        subscription = new
        {
            id = 81, customer = WrongCustomer ? new { id = 38, reference = "another-user" } : Customer,
            product = Product("selected"), product_price_in_cents = 1005, currency = "EUR", state = State,
            next_assessment_at = "2030-04-05T00:00:00Z", current_period_ends_at = "2030-04-01T00:00:00Z"
        }
    };

    private static HttpResponseMessage Json(object body, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = JsonContent.Create(body) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests++;
        var uri = request.RequestUri!;
        Assert.AreEqual("billing.invalid", uri.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
        Assert.AreEqual("fake-key:X", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
        if (Failure.HasValue)
            return Json(new { errors = new[] { "private billing detail" } }, Failure.Value);

        switch (request.Method.Method, uri.AbsolutePath)
        {
            case ("GET", "/prefix/site.json"):
                return Json(new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
            case ("GET", "/prefix/product_families/handle:demo-family/products.json"):
                return Json(new[]
                {
                    new { product = Product("selected") },
                    new { product = Product("foreign", "other") },
                    new { product = Product("card", card: true) },
                    new { product = Product("old", archived: "2025-01-01T00:00:00Z") }
                });
            case ("GET", "/prefix/customers/lookup.json"):
                return CustomerReference != null && uri.Query == $"?reference={CustomerReference}"
                    ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
            case ("POST", "/prefix/customers.json"):
                var customer = (await ReadPost(request, cancellationToken)).GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                CustomerReference = customer.GetProperty("reference").GetString();
                Assert.IsFalse(string.IsNullOrWhiteSpace(CustomerReference));
                CustomersCreated++;
                return Json(new { customer = Customer });
            case ("GET", "/prefix/customers/37/subscriptions.json"):
                return Json(SubscriptionsCreated == 0 ? Array.Empty<object>() : new[] { Subscription });
            case ("POST", "/prefix/subscriptions.json"):
                var subscription = (await ReadPost(request, cancellationToken)).GetProperty("subscription");
                Assert.AreEqual(37, subscription.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("selected", subscription.GetProperty("product_handle").GetString());
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                if (RejectCreate.HasValue)
                    return Json(new { errors = new[] { "private billing detail" } }, RejectCreate.Value);
                await Task.Delay(30, cancellationToken);
                SubscriptionsCreated++;
                if (LoseCreateResponse)
                    throw new TaskCanceledException("Response timed out after enrollment.");
                return ConflictOnCreate ? new HttpResponseMessage(HttpStatusCode.Conflict) : Json(Subscription, HttpStatusCode.Created);
            default:
                throw new InvalidOperationException($"Unexpected billing request to {uri.AbsolutePath}");
        }
    }

    private static async Task<JsonElement> ReadPost(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.GetProperty("uniqueness_token").GetString()));
        return body;
    }
}
