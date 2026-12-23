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

// Stateful HTTP boundary for the Maxio endpoints used by the application.
internal sealed class BillingHandler : HttpMessageHandler
{
    private string? _reference;
    public int Requests { get; private set; }
    public int CustomersCreated { get; private set; }
    public int SubscriptionsCreated { get; private set; }
    public string State { get; set; } = "active";
    public int CatalogPrice { get; set; } = 1200;
    public bool LoseWriteResponses { get; set; }
    public bool RateLimited { get; set; }
    public bool WrongOwner { get; set; }
    public bool TestSite { get; set; } = true;
    public bool RejectEnrollment { get; set; }

    private object Product(string handle, string family = "sample", bool archived = false, bool requiresCard = false) =>
        new
        {
            id = 88, name = "Monthly", handle, price_in_cents = CatalogPrice, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = requiresCard,
            archived_at = archived ? "2024-01-01T00:00:00Z" : null
        };

    private object Customer => new { id = 19, reference = _reference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 71, state = State, product = Product("monthly"), product_price_in_cents = 1200,
            currency = "GBP", next_assessment_at = "2030-10-11T10:00:00Z",
            current_period_ends_at = "2030-11-11T10:00:00Z",
            customer = WrongOwner ? new { id = 20, reference = "someone" } : Customer
        }
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests++;
        Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")),
            request.Headers.Authorization!.ToString());

        if (RateLimited)
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                { Content = new StringContent("private provider details") };

        if (request.Method == HttpMethod.Get)
        {
            return request.RequestUri.AbsolutePath switch
            {
                "/v1/site.json" => Json(new { site = new { currency = "GBP", test = TestSite } }),
                "/v1/products.json" => Json(new[]
                {
                    new { product = Product("monthly") },
                    new { product = Product("other-family", "elsewhere") },
                    new { product = Product("archived", archived: true) },
                    new { product = Product("card-only", requiresCard: true) }
                }),
                "/v1/customers/lookup.json" => _reference != null && request.RequestUri.Query == $"?reference={_reference}"
                    ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound),
                "/v1/customers/19/subscriptions.json" => Json(SubscriptionsCreated == 0
                    ? Array.Empty<object>() : new[] { Subscription }),
                _ => throw new AssertFailedException("Unexpected billing read")
            };
        }

        Assert.AreEqual(HttpMethod.Post, request.Method);
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
        Assert.IsTrue(Guid.TryParse(body.GetProperty("uniqueness_token").GetString(), out _));
        await Task.Delay(20, token);
        switch (request.RequestUri.AbsolutePath)
        {
            case "/v1/customers.json":
                CustomersCreated++;
                var customer = body.GetProperty("customer");
                _reference = customer.GetProperty("reference").GetString();
                Assert.IsTrue(Guid.TryParse(_reference, out _));
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                if (LoseWriteResponses)
                    throw new HttpRequestException("Connection lost after commit");
                return Json(new { customer = Customer }, HttpStatusCode.Created);
            case "/v1/subscriptions.json":
                if (RejectEnrollment)
                    return Json(new { errors = new[] { "private provider details" } }, HttpStatusCode.UnprocessableEntity);
                SubscriptionsCreated++;
                var subscription = body.GetProperty("subscription");
                Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                Assert.AreEqual(19, subscription.GetProperty("customer_id").GetInt32());
                Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                if (LoseWriteResponses)
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                return Json(Subscription, HttpStatusCode.Created);
            default:
                throw new AssertFailedException("Unexpected billing write");
        }
    }

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };
}
