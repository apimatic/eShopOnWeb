using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class MaxioClientInvoicingTests
{
    // Field names and enum values follow Site-Response, Create-Subscription and
    // Collection-Method in the checked-in Maxio specification.
    private const string SubscriptionResponse = """
        {"subscription":{"id":501,"state":"active","reference":"subscription-ref",
        "customer":{"id":42,"reference":"customer-ref"},
        "product":{"id":7,"name":"Test plan","handle":"test-plan"}}}
        """;

    [DataTestMethod]
    [DataRow(true, "remittance")]
    [DataRow(false, "invoice")]
    public async Task CreateSubscriptionSelectsCollectionMethodFromSite(bool relationshipInvoicing, string expectedMethod)
    {
        using var handler = new RecordingHandler(request => request.Method == HttpMethod.Get
            ? JsonResponse(HttpStatusCode.OK, $"{{\"site\":{{\"relationship_invoicing_enabled\":{relationshipInvoicing.ToString().ToLowerInvariant()}}}}}")
            : JsonResponse(HttpStatusCode.Created, SubscriptionResponse));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var subscription = await client.CreateSubscriptionAsync(42, "test-plan", "subscription-ref", CancellationToken.None);

        Assert.AreEqual(501, subscription.Id);
        Assert.AreEqual(42, subscription.Customer?.Id);
        Assert.AreEqual(2, handler.Requests.Count);
        var site = handler.Requests[0];
        var create = handler.Requests[1];
        Assert.AreEqual(HttpMethod.Get, site.Method);
        Assert.AreEqual("/api-prefix/site.json", site.Uri.AbsolutePath);
        Assert.AreEqual(string.Empty, site.Uri.Query);
        Assert.IsNull(site.Body);
        Assert.AreEqual(HttpMethod.Post, create.Method);
        Assert.AreEqual("/api-prefix/subscriptions.json", create.Uri.AbsolutePath);
        Assert.AreEqual(string.Empty, create.Uri.Query);
        Assert.AreEqual("application/json", create.ContentType);

        using var body = JsonDocument.Parse(create.Body!);
        var root = body.RootElement;
        Assert.AreEqual(1, root.EnumerateObject().Count());
        var request = root.GetProperty("subscription");
        Assert.AreEqual(4, request.EnumerateObject().Count());
        Assert.AreEqual(42, request.GetProperty("customer_id").GetInt32());
        Assert.AreEqual("test-plan", request.GetProperty("product_handle").GetString());
        Assert.AreEqual("subscription-ref", request.GetProperty("reference").GetString());
        Assert.AreEqual(expectedMethod, request.GetProperty("payment_collection_method").GetString());
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedSubscriptionPostIsNotRetried(bool transportFailure)
    {
        using var handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
                return JsonResponse(HttpStatusCode.OK, "{\"site\":{\"relationship_invoicing_enabled\":true}}");
            if (transportFailure) throw new HttpRequestException("Simulated transport failure");
            return JsonResponse(HttpStatusCode.ServiceUnavailable, "{}");
        });
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var error = await Assert.ThrowsExceptionAsync<MaxioException>(() =>
            client.CreateSubscriptionAsync(42, "test-plan", "subscription-ref", CancellationToken.None));

        Assert.AreEqual("create subscription", error.Operation);
        Assert.AreEqual(transportFailure ? (HttpStatusCode?)null : HttpStatusCode.ServiceUnavailable, error.StatusCode);
        Assert.AreEqual(2, handler.Requests.Count);
        Assert.AreEqual(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
        Assert.AreEqual("/api-prefix/subscriptions.json", handler.Requests[1].Uri.AbsolutePath);
    }

    [TestMethod]
    public async Task PlanPricesUseSiteCurrencyAndDocumentedPagination()
    {
        using var handler = new RecordingHandler(request =>
        {
            if (request.Uri.AbsolutePath.EndsWith("/site.json", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "{\"site\":{\"currency\":\"EUR\"}}");
            if (request.Uri.Query.Contains("page=1", StringComparison.Ordinal))
                return JsonResponse(HttpStatusCode.OK, "[{\"product\":{\"id\":7,\"name\":\"Test plan\",\"handle\":\"test-plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\"}}]");
            return JsonResponse(HttpStatusCode.OK, "[]");
        });
        using var http = new HttpClient(handler);
        var products = await CreateClient(http).GetProductsAsync(CancellationToken.None);
        Assert.AreEqual(1, products.Count);
        Assert.AreEqual("EUR", products[0].Currency);
        Assert.AreEqual(2900L, products[0].PriceInCents);
        Assert.AreEqual("/api-prefix/product_families/handle:test-family/products.json", handler.Requests[1].Uri.AbsolutePath);
        Assert.AreEqual(3, handler.Requests.Count);
    }

    [TestMethod]
    public async Task MissingInvoicingModeDoesNotPostSubscription()
    {
        // The site schema does not require this field; absence must not silently choose a billing mode.
        using var handler = new RecordingHandler(_ => JsonResponse(HttpStatusCode.OK, "{\"site\":{}}"));
        using var http = new HttpClient(handler);
        var client = CreateClient(http);

        var error = await Assert.ThrowsExceptionAsync<MaxioException>(() =>
            client.CreateSubscriptionAsync(42, "test-plan", "subscription-ref", CancellationToken.None));

        Assert.AreEqual("read site", error.Operation);
        Assert.AreEqual(1, handler.Requests.Count);
        Assert.AreEqual(HttpMethod.Get, handler.Requests[0].Method);
        Assert.AreEqual("/api-prefix/site.json", handler.Requests[0].Uri.AbsolutePath);
    }

    private static MaxioClient CreateClient(HttpClient http) => new(http, Options.Create(new MaxioOptions
    {
        BaseUrl = "https://maxio.invalid/api-prefix/",
        ApiKey = "not-a-real-key",
        ProductFamilyHandle = "test-family"
    }));

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? ContentType, string? Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<CapturedRequest, HttpResponseMessage> _respond;
        public List<CapturedRequest> Requests { get; } = new();

        public RecordingHandler(Func<CapturedRequest, HttpResponseMessage> respond) => _respond = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var captured = new CapturedRequest(request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.MediaType,
                request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            Requests.Add(captured);
            return _respond(captured);
        }
    }
}
