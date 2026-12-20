using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioClientTests
{
    [TestMethod]
    public async Task CreateSubscriptionPostsSpecShapedPayloadAndReadsResponse()
    {
        string? body = null;
        var client = CreateClient((request, _) =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/subscriptions.json", request.RequestUri!.AbsolutePath);
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Json(HttpStatusCode.Created,
                "{\"subscription\":{\"id\":42,\"state\":\"active\",\"product\":{\"id\":7,\"handle\":\"pro\"}}}");
        });

        var result = await client.CreateSubscriptionAsync(new MaxioSubscriptionCreate
        {
            CustomerId = 9,
            ProductId = 7,
            Reference = "user:pro",
            PaymentCollectionMethod = "remittance"
        }, CancellationToken.None);

        Assert.AreEqual(42, result.Id);
        Assert.IsNotNull(body);
        using var payload = JsonDocument.Parse(body);
        var subscription = payload.RootElement.GetProperty("subscription");
        Assert.AreEqual(9, subscription.GetProperty("customer_id").GetInt32());
        Assert.AreEqual(7, subscription.GetProperty("product_id").GetInt32());
        Assert.AreEqual("user:pro", subscription.GetProperty("reference").GetString());
        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
    }

    [TestMethod]
    public async Task CustomerLookupTreatsNotFoundAsAbsent()
    {
        var client = CreateClient((request, _) =>
        {
            Assert.AreEqual("/customers/lookup.json", request.RequestUri!.AbsolutePath);
            Assert.AreEqual("reference=user%40example.com", request.RequestUri.Query.TrimStart('?'));
            return Json(HttpStatusCode.NotFound, "{\"errors\":[\"not found\"]}");
        });

        Assert.IsNull(await client.LookupCustomerByReferenceAsync("user@example.com", CancellationToken.None));
    }

    [TestMethod]
    public async Task ErrorsFromBothDocumentedShapesAreExposed()
    {
        var client = CreateClient((_, _) => Json(HttpStatusCode.UnprocessableEntity,
            "{\"errors\":{\"email\":[\"is invalid\"],\"base\":[\"duplicate\"]}}"));

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(() =>
            client.CreateCustomerAsync(new MaxioCustomerCreate(), CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.IsTrue(exception.Errors.Contains("is invalid"));
        Assert.IsTrue(exception.Errors.Contains("duplicate"));
    }

    private static MaxioClient CreateClient(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder)
    {
        var httpClient = new HttpClient(new StubHandler(responder))
        {
            BaseAddress = new Uri("https://example.chargify.com")
        };
        return new MaxioClient(httpClient, NullLogger<MaxioClient>.Instance);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request, cancellationToken));
    }
}
