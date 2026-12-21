using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.WireModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Maxio;

/// <summary>Contract tests for the hand-written client: they assert the exact
/// spec paths, wrapper keys and BasicAuth scheme without calling Maxio.</summary>
[TestClass]
public class MaxioClientTest
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return _respond(request);
        }
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubFactory(HttpMessageHandler handler) => _handler = handler;

        public HttpClient CreateClient(string name) => new(_handler) { BaseAddress = new Uri("https://example.test") };
    }

    private static MaxioClient CreateClient(StubHandler handler, string apiKey = "test-key") =>
        new(new StubFactory(handler),
            Options.Create(new MaxioSettings { ApiKey = apiKey, Subdomain = "test-site", ProductFamilyHandle = "test-family" }),
            NullLogger<MaxioClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [TestMethod]
    public async Task CustomerLookupUsesSpecPathAndBasicAuth()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK, "{\"customer\":{\"id\":42,\"reference\":\"eshop-user:user-1\"}}"));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("eshop-user:user-1", CancellationToken.None);

        Assert.AreEqual(42, customer!.Id);
        Assert.AreEqual("/customers/lookup.json?reference=eshop-user%3Auser-1", handler.Requests[0].RequestUri!.PathAndQuery);
        var authorization = handler.Requests[0].Headers.Authorization!;
        Assert.AreEqual("Basic", authorization.Scheme);
        Assert.AreEqual(Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), authorization.Parameter);
    }

    [TestMethod]
    public async Task MissingSubscriptionLookupReturnsNull()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.NotFound, "not found"));
        var client = CreateClient(handler);

        var subscription = await client.FindSubscriptionByReferenceAsync("missing", CancellationToken.None);

        Assert.IsNull(subscription);
        Assert.AreEqual("/subscriptions/lookup.json?reference=missing", handler.Requests[0].RequestUri!.PathAndQuery);
    }

    [TestMethod]
    public async Task ProductFamilyHandleIsPrefixedAndEnvelopeUnwrapped()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.OK,
            "[{\"product\":{\"id\":7,\"handle\":\"pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}," +
            "{\"product\":{\"id\":8,\"handle\":\"basic\",\"price_in_cents\":2900}}]"));
        var client = CreateClient(handler);

        var products = await client.ListProductsForFamilyAsync("my-family", CancellationToken.None);

        Assert.AreEqual(2, products.Count);
        Assert.AreEqual(29900, products[0].PriceInCents);
        Assert.IsTrue(handler.Requests[0].RequestUri!.PathAndQuery.StartsWith("/product_families/handle:my-family/products.json"));
    }

    [TestMethod]
    public async Task CreateSubscriptionUsesSpecEnvelopeAndRemittance()
    {
        var handler = new StubHandler(request => request.Method == HttpMethod.Post
            ? Json(HttpStatusCode.Created, "{\"subscription\":{\"id\":99,\"state\":\"active\"}}")
            : Json(HttpStatusCode.NotFound, "not found"));
        var client = CreateClient(handler);

        var created = await client.CreateSubscriptionAsync(new CreateSubscriptionBody
        {
            ProductHandle = "pro",
            CustomerId = 42,
            Reference = "eshop-user:user-1:pro"
        }, CancellationToken.None);

        Assert.AreEqual(99, created.Id);
        Assert.AreEqual("/subscriptions.json", handler.Requests[0].RequestUri!.AbsolutePath);
        StringAssert.Contains(handler.Bodies[0], "\"subscription\"");
        StringAssert.Contains(handler.Bodies[0], "\"product_handle\":\"pro\"");
        StringAssert.Contains(handler.Bodies[0], "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(handler.Bodies[0], "\"reference\":\"eshop-user:user-1:pro\"");
    }

    [TestMethod]
    public async Task ErrorBodyIsReducedToMessage()
    {
        var handler = new StubHandler(_ => Json(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":[\"No payment method was on file.\"]}"));
        var client = CreateClient(handler);

        await Assert.ThrowsExceptionAsync<MaxioApiException>(async () =>
            await client.CreateSubscriptionAsync(new CreateSubscriptionBody(), CancellationToken.None));

        try
        {
            await client.CreateSubscriptionAsync(new CreateSubscriptionBody(), CancellationToken.None);
        }
        catch (MaxioApiException ex)
        {
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
            Assert.AreEqual("No payment method was on file.", ex.Message);
        }
    }
}
