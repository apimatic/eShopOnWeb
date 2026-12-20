using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class MaxioApiClientTests
{
    private static MaxioApiClient CreateClient(StubHandler handler) =>
        new(
            new HttpClient(handler) { BaseAddress = TestSettings.CreateBaseAddress() },
            Options.Create(TestSettings.Settings),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<MaxioApiClient>.Instance);

    [TestMethod]
    public void BaseAddressUsesConfiguredOverrideVerbatim()
    {
        var overridden = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "ignored-when-override-is-set",
            ProductFamilyHandle = "test-family",
            BaseUrl = "https://custom.api.example/billing/root"
        };

        Assert.AreEqual("https://custom.api.example/billing/root/", overridden.CreateBaseAddress().AbsoluteUri);
        Assert.AreEqual(
            "https://test-site.chargify.com/",
            TestSettings.Settings.CreateBaseAddress().AbsoluteUri);
    }

    [TestMethod]
    public async Task ListsProductsFromBareArrayAndUsesBasicAuth()
    {
        var handler = new StubHandler(request =>
        {
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(
                Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:X")),
                request.Headers.Authorization?.Parameter);
            Assert.IsTrue(request.RequestUri!.AbsoluteUri.Contains("handle%3Atest-family"));

            return Task.FromResult(StubHandler.Json("""
                [{"product":{"id":1,"handle":"pro","name":"Pro","price_in_cents":29900,
                  "interval":1,"interval_unit":"month"}},
                 {"product":{"id":2,"handle":"basic","name":"Basic","price_in_cents":2900,
                  "interval":1,"interval_unit":"month"}}]
                """));
        });

        var products = await CreateClient(handler).ListProductsAsync(CancellationToken.None);

        Assert.AreEqual(2, products.Count);
        Assert.AreEqual("pro", products[0].Handle);
        Assert.AreEqual(29900, products[0].PriceInCents);
    }

    [TestMethod]
    public async Task LookupTreatsNotFoundAsNullAndDeserializesCustomer()
    {
        var found = false;
        var handler = new StubHandler(_ => Task.FromResult(found
            ? StubHandler.Json("""{"customer":{"id":42,"reference":"eshop-onweb:user-1"}}""")
            : StubHandler.Empty(HttpStatusCode.NotFound)));

        var client = CreateClient(handler);
        Assert.IsNull(await client.FindCustomerByReferenceAsync("eshop-onweb:user-1", CancellationToken.None));

        found = true;
        var customer = await client.FindCustomerByReferenceAsync("eshop-onweb:user-1", CancellationToken.None);
        Assert.AreEqual(42, customer!.Id);
    }

    [TestMethod]
    public async Task CreateSubscriptionSendsDocumentedPayload()
    {
        string? body = null;
        var handler = new StubHandler(async request =>
        {
            body = await request.Content!.ReadAsStringAsync();
            return StubHandler.Json("""{"subscription":{"id":7,"state":"active","reference":"eshop-sub:user-1:pro"}}""");
        });

        var request = new CreateSubscriptionRequest
        {
            Subscription = new CreateSubscriptionAttributes
            {
                CustomerId = 42,
                ProductHandle = "pro",
                Reference = "eshop-sub:user-1:pro",
                PaymentCollectionMethod = "remittance"
            },
            UniquenessToken = "11111111-1111-4111-8111-111111111111"
        };

        var subscription = await CreateClient(handler).CreateSubscriptionAsync(request, CancellationToken.None);

        Assert.AreEqual(7, subscription.Id);
        StringAssert.Contains(body!, "\"product_handle\":\"pro\"");
        StringAssert.Contains(body!, "\"customer_id\":42");
        StringAssert.Contains(body!, "\"reference\":\"eshop-sub:user-1:pro\"");
        StringAssert.Contains(body!, "\"uniqueness_token\":\"11111111-1111-4111-8111-111111111111\"");
        StringAssert.Contains(body!, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ExposesMaxioErrorsWithoutCredentials()
    {
        var handler = new StubHandler(_ => Task.FromResult(StubHandler.Json(
            """{"errors":["No payment method was on file"]}""", HttpStatusCode.UnprocessableEntity)));

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(() =>
            CreateClient(handler).ListProductsAsync(CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.AreEqual("No payment method was on file", exception.Errors[0]);
        Assert.IsFalse(exception.Message.Contains("test-key"));
    }

    private static class TestSettings
    {
        public static readonly MaxioSettings Settings = new()
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };

        public static Uri CreateBaseAddress() => Settings.CreateBaseAddress();
    }
}

internal sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return await responder(request);
    }

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    public static HttpResponseMessage Empty(HttpStatusCode status) => new(status);
}
