using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSignupTest
{
    [TestMethod]
    public async Task ConcurrentSignupWaitsForMaxioToConfirmTheExistingSubscription()
    {
        using var handler = new ConcurrentSignupHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://billing.example.test/api-prefix") };
        var billing = new MaxioBilling(http, Options.Create(new MaxioOptions { ProductFamilyHandle = "memberships" }),
            NullLogger<MaxioBilling>.Instance);
        var user = new ApplicationUser { Id = "shopper-id", Email = "shopper@example.test" };

        var confirmation = await billing.SubscribeAsync(user, "monthly", CancellationToken.None);
        var replay = await billing.SubscribeAsync(user, "monthly", CancellationToken.None);

        Assert.IsNotNull(confirmation);
        Assert.AreEqual(52L, confirmation.Id);
        Assert.AreEqual("monthly", confirmation.PlanHandle);
        Assert.AreEqual(1500L, confirmation.PriceInCents);
        Assert.AreEqual("active", confirmation.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), confirmation.NextBillingAt);
        Assert.AreEqual(confirmation, replay);
        Assert.AreEqual(1, handler.SubscriptionAttempts);
        Assert.AreEqual(4, handler.SubscriptionLookups);
    }

    private sealed class ConcurrentSignupHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;

        public int SubscriptionAttempts { get; private set; }
        public int SubscriptionLookups { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);

            switch (uri.AbsolutePath)
            {
                case "/api-prefix/subscriptions/lookup.json":
                    return LookupSubscription(uri.Query);
                case "/api-prefix/product_families/handle:memberships/products.json":
                    return Json(new[] { new { product = Product } });
                case "/api-prefix/site.json":
                    return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/api-prefix/customers/lookup.json":
                    _customerReference = GetReference(uri.Query);
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/api-prefix/customers.json":
                    return Json(new { customer = new { id = 24, reference = _customerReference } });
                case "/api-prefix/subscriptions.json":
                    SubscriptionAttempts++;
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(_subscriptionReference, subscription.GetProperty("reference").GetString());
                    Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                default:
                    Assert.Fail($"Unexpected Maxio request to {uri.AbsolutePath}");
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private HttpResponseMessage LookupSubscription(string query)
        {
            var reference = GetReference(query);
            if (++SubscriptionLookups == 1)
            {
                _subscriptionReference = reference;
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            Assert.AreEqual(_subscriptionReference, reference);
            var pending = SubscriptionLookups == 2;
            return Json(new
            {
                subscription = new
                {
                    id = 52,
                    reference,
                    state = pending ? "pending" : "active",
                    next_assessment_at = pending ? null : "2027-02-01T00:00:00Z",
                    currency = "USD",
                    product_price_in_cents = 1500,
                    product = Product,
                    customer = new { id = 24, reference = _customerReference }
                }
            });
        }

        private static object Product => new
        {
            handle = "monthly",
            name = "Monthly membership",
            price_in_cents = 1500,
            interval = 1,
            interval_unit = "month",
            require_credit_card = false
        };

        private static string GetReference(string query)
        {
            const string prefix = "?reference=";
            Assert.IsTrue(query.StartsWith(prefix, StringComparison.Ordinal));
            return Uri.UnescapeDataString(query[prefix.Length..]);
        }

        private static HttpResponseMessage Json(object response) => new(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
    }
}
