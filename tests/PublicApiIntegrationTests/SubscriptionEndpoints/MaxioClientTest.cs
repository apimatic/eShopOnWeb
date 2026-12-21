using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Verifies the wire contract of the HTTP transport without contacting Maxio.
/// </summary>
[TestClass]
public class MaxioClientTest
{
    [TestMethod]
    public async Task Products_are_read_from_configured_family_with_basic_auth()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual(
                "https://billing.example.test/api/product_families/handle:another-family/products.json?page=1&per_page=200",
                request.RequestUri?.ToString());
            Assert.AreEqual("Basic ZHVtbXkta2V5Ong=", request.Headers.Authorization?.ToString());

            return Json(
                "[{\"product\":{\"id\":7,\"handle\":\"gold\",\"name\":\"Gold\",\"price_in_cents\":1234," +
                "\"interval\":1,\"interval_unit\":\"month\",\"product_family\":{\"handle\":\"another-family\"}}}]");
        });

        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "dummy-key",
            ProductFamilyHandle = "another-family",
            BaseUrl = "https://billing.example.test/api/"
        });

        var plans = await client.ListSubscriptionPlansAsync(CancellationToken.None);

        Assert.AreEqual(1, plans.Count);
        Assert.AreEqual("gold", plans[0].Handle);
        Assert.AreEqual(1234, plans[0].PriceInCents);
        Assert.AreEqual("another-family", plans[0].ProductFamily?.Handle);
    }

    [TestMethod]
    public async Task Subscription_creation_uses_remittance_and_never_sends_card_data()
    {
        string? body = null;
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("https://sub.chargify.com/subscriptions.json", request.RequestUri?.ToString());
            body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json("{\"subscription\":{\"id\":42,\"state\":\"active\",\"reference\":\"eshop:u:gold\"}}", HttpStatusCode.Created);
        });

        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "dummy-key",
            Subdomain = "sub",
            ProductFamilyHandle = "another-family"
        });

        var subscription = await client.CreateSubscriptionAsync(99, "gold", "eshop:u:gold", CancellationToken.None);

        Assert.AreEqual(42, subscription.Id);
        Assert.AreEqual("active", subscription.State);
        StringAssert.Contains(body!, "\"product_handle\":\"gold\"");
        StringAssert.Contains(body!, "\"customer_id\":99");
        StringAssert.Contains(body!, "\"payment_collection_method\":\"remittance\"");
        Assert.IsFalse(body!.Contains("credit_card", StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(body.Contains("payment_profile", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public async Task Lookup_returns_null_for_missing_customer()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "dummy-key",
            Subdomain = "sub",
            ProductFamilyHandle = "another-family"
        });

        var customer = await client.FindCustomerAsync("eshop:missing", CancellationToken.None);

        Assert.IsNull(customer);
    }

    [TestMethod]
    public void Base_url_override_is_used_verbatim_when_present()
    {
        var options = new MaxioOptions
        {
            Subdomain = "ignored",
            BaseUrl = "https://custom.maxio.test/root"
        };

        Assert.AreEqual("https://custom.maxio.test/root/", options.GetApiBaseUrl());
    }

    private static MaxioClient CreateClient(HttpMessageHandler handler, MaxioOptions options)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(options.GetApiBaseUrl()) };
        return new MaxioClient(httpClient, Options.Create(options), NullLogger<MaxioClient>.Instance);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_respond(request));
    }
}
