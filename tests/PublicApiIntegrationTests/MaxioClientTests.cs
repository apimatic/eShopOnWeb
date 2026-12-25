using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioClientTests
{
    [TestMethod]
    public async Task Plans_use_family_handle_basic_auth_and_all_pages()
    {
        int calls = 0;
        using var client = CreateClient(async request =>
        {
            calls++;
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes("example-key:x")), request.Headers.Authorization?.Parameter);
            Assert.AreEqual("/prefix/product_families/handle:sample-family/products.json", request.RequestUri?.AbsolutePath);
            StringAssert.Contains(request.RequestUri!.Query, "per_page=200");
            StringAssert.Contains(request.RequestUri.Query, $"page={calls}");
            await Task.CompletedTask;
            return Json(HttpStatusCode.OK, calls == 1 ? "[{\"product\":{\"id\":1,\"handle\":\"basic\",\"price_in_cents\":2900}}]" : "[]");
        });
        var products = await client.ListActiveProductsAsync();
        Assert.AreEqual(2, calls);
        Assert.AreEqual(1, products.Count);
        Assert.AreEqual("basic", products[0].Handle);
        Assert.AreEqual(2900L, products[0].PriceInCents);
    }

    [TestMethod]
    public async Task Customer_search_requires_an_exact_reference_match()
    {
        int calls = 0;
        using var client = CreateClient(request =>
        {
            calls++;
            StringAssert.Contains(request.RequestUri!.Query, "q=customer-1");
            return Task.FromResult(Json(HttpStatusCode.OK, calls == 1
                ? "[{\"customer\":{\"id\":1,\"reference\":\"customer-10\"}},{\"customer\":{\"id\":2,\"reference\":\"customer-1\"}}]"
                : "[]"));
        });
        var customer = await client.LookupCustomerAsync("customer-1");
        Assert.AreEqual(2L, customer?.Id);
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public async Task Subscription_create_uses_remittance_and_never_retries_a_rejection()
    {
        int calls = 0;
        using var client = CreateClient(async request =>
        {
            calls++;
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/prefix/subscriptions.json", request.RequestUri?.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var subscription = body.RootElement.GetProperty("subscription");
            Assert.AreEqual(123, subscription.GetProperty("customer_id").GetInt64());
            Assert.AreEqual("basic", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual("operation-reference", subscription.GetProperty("reference").GetString());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"rejected\"]}");
        });
        var error = await Assert.ThrowsExceptionAsync<MaxioApiException>(() => client.CreateSubscriptionAsync(123, "basic", "operation-reference"));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, error.StatusCode);
        Assert.AreEqual(1, calls);
        Assert.IsFalse(error.Message.Contains("rejected", StringComparison.Ordinal));
    }

    private static MaxioClient CreateClient(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) => new(
        new HttpClient(new StubHandler(handler)), Options.Create(new MaxioOptions
        {
            ApiKey = "example-key", Subdomain = "unused", ProductFamilyHandle = "sample-family", BaseUrl = "https://example.invalid/prefix/"
        }));

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handler(request);
    }
}
