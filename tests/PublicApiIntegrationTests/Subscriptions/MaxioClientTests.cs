using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioClientTests
{
    [TestMethod]
    public async Task UsesSpecPathsBasicAuthAndWrappedBodies()
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families/handle:test-family.json")
                return Response(HttpStatusCode.OK, """{"product_family":{"id":42,"handle":"test-family","name":"Family"}}""");
            if (path == "/product_families/42/products.json")
                return Response(HttpStatusCode.OK, """[{"product":{"id":7,"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
            if (path == "/customers/lookup.json")
                return Response(HttpStatusCode.NotFound, "Not Found");
            if (path == "/customers.json")
                return Response(HttpStatusCode.OK, """{"customer":{"id":99,"reference":"eshop:user","email":"user@example.com"}}""");
            if (path == "/subscriptions.json")
                return Response(HttpStatusCode.Created, """{"subscription":{"id":123,"state":"active","product_price_in_cents":29900,"current_period_ends_at":"2027-01-01T00:00:00Z","product":{"id":7,"handle":"pro"},"customer":{"id":99}}}""");

            return Response(HttpStatusCode.NotFound, "unexpected path " + path);
        });

        var http = new HttpClient(handler);
        var client = new MaxioClient(http,
            Options.Create(new MaxioOptions
            {
                ApiKey = "unit-test-key",
                Subdomain = "unit-test-site",
                ProductFamilyHandle = "test-family"
            }),
            NullLogger<MaxioClient>.Instance);

        var family = await client.GetProductFamilyByHandleAsync("test-family", CancellationToken.None);
        Assert.AreEqual(42, family!.Id);

        var products = await client.ListProductsInFamilyAsync("42", CancellationToken.None);
        Assert.AreEqual(1, products.Count);
        Assert.AreEqual("pro", products[0].Handle);
        Assert.AreEqual(29900, products[0].PriceInCents);

        Assert.IsNull(await client.LookupCustomerByReferenceAsync("eshop:user", CancellationToken.None));

        var customer = await client.CreateCustomerAsync("eshop:user", "user@example.com", "user", "Customer", CancellationToken.None);
        Assert.AreEqual(99, customer.Id);

        var subscription = await client.CreateSubscriptionAsync(7, 99, "eshop:user:pro", CancellationToken.None);
        Assert.AreEqual(123, subscription.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.CurrentPeriodEndsAt);

        // Spec security scheme: Basic with API key as username and literal "x" as password.
        Assert.AreEqual("Basic dW5pdC10ZXN0LWtleTp4", http.DefaultRequestHeaders.Authorization!.ToString());
        Assert.AreEqual("https://unit-test-site.chargify.com/", http.BaseAddress!.ToString());
        CollectionAssert.AreEqual(new[]
        {
            "/product_families/handle:test-family.json",
            "/product_families/42/products.json?page=1&per_page=200",
            "/customers/lookup.json?reference=eshop%3Auser",
            "/customers.json",
            "/subscriptions.json"
        }, handler.Paths);

        using var customerBody = JsonDocument.Parse(handler.Bodies[3]);
        Assert.AreEqual("eshop:user", customerBody.RootElement.GetProperty("customer").GetProperty("reference").GetString());
        using var subscriptionBody = JsonDocument.Parse(handler.Bodies[4]);
        var wrapped = subscriptionBody.RootElement.GetProperty("subscription");
        Assert.AreEqual(7, wrapped.GetProperty("product_id").GetInt32());
        Assert.AreEqual(99, wrapped.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("eshop:user:pro", wrapped.GetProperty("reference").GetString());
        Assert.AreEqual("remittance", wrapped.GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task HonoursVerbatimBaseUrlOverride()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.OK, """{"product_family":{"id":1}}"""));
        var http = new HttpClient(handler);
        var client = new MaxioClient(http,
            Options.Create(new MaxioOptions
            {
                ApiKey = "unit-test-key",
                BaseUrl = "https://custom.example.test/maxio/v1/"
            }),
            NullLogger<MaxioClient>.Instance);

        await client.GetProductFamilyByHandleAsync("family", CancellationToken.None);

        Assert.AreEqual("https://custom.example.test/maxio/v1/", http.BaseAddress!.ToString());
        Assert.AreEqual("/maxio/v1/product_families/handle:family.json", handler.Paths[0]);
    }

    [TestMethod]
    public async Task ExposesMaxioValidationErrors()
    {
        var handler = new RecordingHandler(_ => Response(HttpStatusCode.UnprocessableEntity,
            """{"errors":["First name: cannot be blank."]}"""));
        var client = new MaxioClient(new HttpClient(handler),
            Options.Create(new MaxioOptions { ApiKey = "unit-test-key", Subdomain = "site" }),
            NullLogger<MaxioClient>.Instance);

        await Assert.ThrowsExceptionAsync<MaxioApiException>(() =>
            client.CreateCustomerAsync("ref", "user@example.com", "", "Customer", CancellationToken.None));

        try
        {
            await client.CreateCustomerAsync("ref", "user@example.com", "", "Customer", CancellationToken.None);
            Assert.Fail("Expected MaxioApiException.");
        }
        catch (MaxioApiException ex)
        {
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
            StringAssert.Contains(ex.Message, "First name: cannot be blank.");
        }
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public List<string> Paths { get; } = new();
        public List<string> Bodies { get; } = new();

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.PathAndQuery);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return _respond(request);
        }
    }
}
