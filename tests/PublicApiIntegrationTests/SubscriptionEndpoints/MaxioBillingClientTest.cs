using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingClientTest
{
    [TestMethod]
    public async Task GetPlans_UsesHandleBasedProductFamilyPath()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            StringAssert.Contains(request.RequestUri!.AbsolutePath, "/product_families/handle%3Aeshop-subscribe/products.json");
            return Json(
                "[{\"product\":{\"id\":7126957,\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"," +
                "\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"archived_at\":null}}]");
        });
        var client = CreateClient(handler);

        var plans = await client.GetPlansAsync();

        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("eshop-pro", plans[0].Handle);
        Assert.AreEqual(29900, plans[0].PriceInCents);
    }

    [TestMethod]
    public async Task FindCustomerByReference_Treats404AsNotFound()
    {
        var handler = new StubHandler(request =>
        {
            StringAssert.Contains(request.RequestUri!.PathAndQuery, "customers/lookup.json?reference=eshop-user%3Auser-1");
            return new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("{\"errors\":[]}", Encoding.UTF8, "application/json"),
            };
        });

        Assert.IsNull(await CreateClient(handler).FindCustomerByReferenceAsync("eshop-user:user-1"));
    }

    [TestMethod]
    public async Task CreateSubscription_PostsSnakeCaseBodyWithTopLevelUniquenessToken()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/subscriptions.json", request.RequestUri!.AbsolutePath);
            Assert.AreEqual("Basic dGVzdC1rZXk6WA==", request.Headers.Authorization!.ToString());
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json("{\"subscription\":{\"id\":42,\"state\":\"active\",\"reference\":\"eshop-sub:user-1:eshop-pro\"," +
                        "\"next_assessment_at\":\"2027-01-21T02:46:28+05:00\",\"product\":{\"handle\":\"eshop-pro\",\"name\":\"Pro Plan\"}," +
                        "\"product_price_in_cents\":29900}}");
        });

        var subscription = await CreateClient(handler).CreateSubscriptionAsync(new MaxioCreateSubscriptionCommand
        {
            CustomerId = 123,
            ProductHandle = "eshop-pro",
            SubscriptionReference = "eshop-sub:user-1:eshop-pro",
            PaymentCollectionMethod = "remittance",
            UniquenessToken = "token-123",
        });

        Assert.IsNotNull(body);
        StringAssert.Contains(body!, "\"customer_id\":123");
        StringAssert.Contains(body!, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(body!, "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(body!, "\"uniqueness_token\":\"token-123\"");
        Assert.AreEqual(42, subscription.Id);
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
    }

    private static MaxioBillingClient CreateClient(HttpMessageHandler handler)
    {
        var http = new HttpClient(handler) { BaseAddress = new Uri("https://test-site.chargify.com/") };
        http.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")));
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe",
        });
        return new MaxioBillingClient(http, options, new NoOpLogger());
    }

    private static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_respond(request));
    }

    private sealed class NoOpLogger : IAppLogger<MaxioBillingClient>
    {
        public void LogInformation(string message, params object[] args) { }
        public void LogWarning(string message, params object[] args) { }
    }
}
