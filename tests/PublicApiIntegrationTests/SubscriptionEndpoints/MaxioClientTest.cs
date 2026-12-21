using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Verifies that the hand-written client follows the bundled Maxio OpenAPI contract.</summary>
[TestClass]
public class MaxioClientTest
{
    private sealed class StubFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public StubFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public readonly List<string> Methods = new();
        public readonly List<string> Uris = new();
        public readonly List<string> Authorization = new();
        public readonly List<string> Bodies = new();

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method.Method);
            Uris.Add(request.RequestUri!.AbsoluteUri);
            Authorization.Add(request.Headers.Authorization?.ToString() ?? string.Empty);
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return _respond(request);
        }
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private static (MaxioClient Client, RecordingHandler Handler) CreateClient(MaxioOptions options, string responseBody, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new RecordingHandler(_ => Json(responseBody, status));
        var client = new MaxioClient(new StubFactory(handler), Options.Create(options));
        return (client, handler);
    }

    private static MaxioOptions BaseOptions() => new()
    {
        ApiKey = "test-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
        Environment = "US"
    };

    [TestMethod]
    public async Task UsesSpecServerTemplateAndBasicAuthentication()
    {
        var (client, handler) = CreateClient(BaseOptions(), "[{\"product\":{\"id\":1,\"handle\":\"eshop-pro\"}}]");

        await client.ListProductsForFamilyAsync("test-family", CancellationToken.None);

        Assert.AreEqual("GET", handler.Methods[0]);
        Assert.AreEqual("https://test-site.chargify.com/product_families/handle:test-family/products.json?page=1&per_page=200", handler.Uris[0]);
        var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x"));
        Assert.AreEqual(expected, handler.Authorization[0]);
    }

    [TestMethod]
    public async Task UsesSpecEuServerTemplate()
    {
        var options = BaseOptions();
        options.Environment = "EU";
        var (client, handler) = CreateClient(options, "{\"customer\":{\"id\":7,\"reference\":\"ref\"}}");

        await client.FindCustomerByReferenceAsync("ref", CancellationToken.None);

        Assert.AreEqual("https://test-site.ebilling.maxio.com/customers/lookup.json?reference=ref", handler.Uris[0]);
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var options = BaseOptions();
        options.BaseUrl = "https://override.example.test/api/";
        options.Subdomain = string.Empty;
        var (client, handler) = CreateClient(options, "{\"customer\":{\"id\":7,\"reference\":\"ref\"}}");

        await client.FindCustomerByReferenceAsync("a ref", CancellationToken.None);

        Assert.AreEqual("https://override.example.test/api/customers/lookup.json?reference=a%20ref", handler.Uris[0]);
    }

    [TestMethod]
    public async Task MissingCustomerReturnsNull()
    {
        var (client, _) = CreateClient(BaseOptions(), "{}", HttpStatusCode.NotFound);

        var customer = await client.FindCustomerByReferenceAsync("missing", CancellationToken.None);

        Assert.IsNull(customer);
    }

    [TestMethod]
    public async Task CreateSubscriptionUsesSpecPayload()
    {
        var (client, handler) = CreateClient(BaseOptions(),
            "{\"subscription\":{\"id\":99,\"state\":\"active\",\"product_price_in_cents\":29900}}");

        var subscription = await client.CreateSubscriptionAsync("eshop-pro", 42, "sub-ref", CancellationToken.None);

        Assert.AreEqual(99, subscription.Id);
        Assert.AreEqual("POST", handler.Methods[0]);
        Assert.AreEqual("https://test-site.chargify.com/subscriptions.json", handler.Uris[0]);
        StringAssert.Contains(handler.Bodies[0], "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(handler.Bodies[0], "\"customer_id\":42");
        StringAssert.Contains(handler.Bodies[0], "\"reference\":\"sub-ref\"");
        StringAssert.Contains(handler.Bodies[0], "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task ErrorMessagesAreParsedFromSpecErrorShape()
    {
        var (client, _) = CreateClient(BaseOptions(),
            "{\"errors\":[\"Email address: cannot be blank.\"]}", HttpStatusCode.UnprocessableEntity);

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(
            () => client.CreateCustomerAsync("A", "B", "", "ref", CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        StringAssert.Contains(exception.Message, "Email address: cannot be blank.");
    }
}
