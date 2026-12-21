using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioClientTest
{
    [TestMethod]
    public async Task Requests_use_basic_auth_and_the_derived_sandbox_base_url()
    {
        var handler = new StubHandler();
        handler.Enqueue(HttpStatusCode.OK, "{\"customer\":{\"id\":7,\"reference\":\"eshoponweb:user\"}}");
        var client = CreateClient(handler);

        var result = await client.GetAsync<CustomerEnvelope>("customers/lookup.json?reference=eshoponweb%3Auser", CancellationToken.None);

        Assert.AreEqual(7, result!.Customer!.Id);
        Assert.AreEqual("https://unit-test-site.chargify.com/customers/lookup.json?reference=eshoponweb%3Auser",
            handler.Requests.Single().Uri.ToString());
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(
            handler.Requests.Single().Authorization![6..]));
        Assert.AreEqual("unit-test-key:X", decoded);
    }

    [TestMethod]
    public async Task BaseUrl_override_is_used_verbatim()
    {
        var settings = new MaxioSettings
        {
            ApiKey = "unit-test-key",
            Subdomain = "unit-test-site",
            ProductFamilyHandle = "unit-test-family",
            BaseUrl = "https://custom.maxio.test/api/"
        };
        Assert.AreEqual("https://custom.maxio.test/api/", settings.ResolveBaseAddress());

        var handler = new StubHandler();
        handler.Enqueue(HttpStatusCode.OK, "{\"customer\":{\"id\":1}}");
        var client = new MaxioClient(new HttpClient(handler), Options.Create(settings), new MaxioRequestGate());

        await client.GetAsync<CustomerEnvelope>("customers/lookup.json", CancellationToken.None);
        Assert.AreEqual("https://custom.maxio.test/api/customers/lookup.json", handler.Requests.Single().Uri.ToString());
    }

    [TestMethod]
    public async Task Every_post_has_a_uniqueness_token_and_a_root_key()
    {
        var handler = new StubHandler();
        handler.Enqueue(HttpStatusCode.OK, "{\"customer\":{\"id\":9}}");
        var client = CreateClient(handler);
        var token = Guid.Parse("11111111-2222-3333-4444-555555555555");

        await client.PostAsync<CustomerEnvelope>("customers.json", "customer",
            new { email = "user@example.test" }, token, CancellationToken.None);

        var request = handler.Requests.Single();
        Assert.AreEqual(HttpMethod.Post, request.Method);
        Assert.IsTrue(request.Body!.Contains("\"uniqueness_token\":\"11111111-2222-3333-4444-555555555555\"", StringComparison.Ordinal));
        Assert.IsTrue(request.Body.Contains("\"customer\":{\"email\":\"user@example.test\"}", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task List_endpoint_follows_pages_until_an_empty_page()
    {
        var handler = new StubHandler();
        handler.Enqueue(HttpStatusCode.OK, "[{\"subscription\":{\"id\":1}}]");
        handler.Enqueue(HttpStatusCode.OK, "[{\"subscription\":{\"id\":2}}]");
        handler.Enqueue(HttpStatusCode.OK, "[]");
        var client = CreateClient(handler);

        var results = await client.GetListAsync<SubscriptionEnvelope>(
            "customers/1/subscriptions.json?per_page=200", CancellationToken.None);

        Assert.AreEqual(2, results.Count);
        CollectionAssert.AreEqual(
            new[] { "page=1", "page=2", "page=3" },
            handler.Requests.Select(r => r.Uri.Query.Split('&').Last()).ToArray());
    }

    [TestMethod]
    public async Task Not_found_reads_return_null_and_errors_are_parsed()
    {
        var notFoundHandler = new StubHandler();
        notFoundHandler.Enqueue(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}");
        var notFound = await CreateClient(notFoundHandler).GetAsync<CustomerEnvelope>("customers/lookup.json", CancellationToken.None);
        Assert.IsNull(notFound);

        var errorHandler = new StubHandler();
        errorHandler.Enqueue(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"boom\",\"second error\"]}");
        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(() =>
            CreateClient(errorHandler).GetAsync<CustomerEnvelope>("customers/lookup.json", CancellationToken.None));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        CollectionAssert.AreEqual(new[] { "boom", "second error" }, exception.Errors.ToArray());
    }

    private static MaxioClient CreateClient(StubHandler handler)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "unit-test-key",
            Subdomain = "unit-test-site",
            ProductFamilyHandle = "unit-test-family"
        };
        return new MaxioClient(new HttpClient(handler), Options.Create(settings), new MaxioRequestGate());
    }

    private sealed class CustomerEnvelope
    {
        [JsonPropertyName("customer")] public Customer? Customer { get; set; }
    }

    private sealed class Customer
    {
        [JsonPropertyName("id")] public long Id { get; set; }
        [JsonPropertyName("reference")] public string? Reference { get; set; }
    }

    private sealed class SubscriptionEnvelope
    {
        [JsonPropertyName("subscription")] public Subscription? Subscription { get; set; }
    }

    private sealed class Subscription
    {
        [JsonPropertyName("id")] public long Id { get; set; }
    }

    private sealed class RecordedRequest
    {
        public HttpMethod Method { get; init; } = HttpMethod.Get;
        public Uri Uri { get; init; } = new("https://localhost/");
        public string? Authorization { get; init; }
        public string? Body { get; init; }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpResponseMessage>> _responses = new();

        public List<RecordedRequest> Requests { get; } = new();

        public void Enqueue(HttpStatusCode statusCode, string body) =>
            _responses.Enqueue(() => new HttpResponseMessage(statusCode) { Content = new StringContent(body) });

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest
            {
                Method = request.Method,
                Uri = request.RequestUri!,
                Authorization = request.Headers.Authorization?.ToString(),
                Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)
            });
            return _responses.Dequeue()();
        }
    }
}
