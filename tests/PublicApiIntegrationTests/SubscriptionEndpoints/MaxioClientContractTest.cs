using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Verifies that the hand-written client follows the spec's auth, URL templating,
/// request wrappers and error model without contacting Maxio.
/// </summary>
[TestClass]
public class MaxioClientContractTest
{
    [TestMethod]
    public async Task UsesBasicAuthAndVerbatimBaseUrlOverride()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[{\"product_family\":{\"id\":7,\"handle\":\"plans\"}}]", Encoding.UTF8, "application/json")
        });
        var client = CreateClient(handler, new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "ignored-when-base-url-is-set",
            ProductFamilyHandle = "plans",
            BaseUrl = "https://maxio.example.test/api/v1/"
        });

        var families = await client.ListProductFamiliesAsync(CancellationToken.None);

        Assert.AreEqual(1, families.Count);
        Assert.AreEqual("plans", families[0].Handle);
        Assert.AreEqual("https://maxio.example.test/api/v1/product_families.json", handler.Uri);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), handler.Authorization);
        Assert.AreEqual("application/json", handler.Accept);
    }

    [TestMethod]
    public async Task CreatesCustomerWithSpecRequestWrapper()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"customer\":{\"id\":42,\"reference\":\"eshop-web:user\"}}", Encoding.UTF8, "application/json")
        });
        var client = CreateClient(handler);

        var customer = await client.CreateCustomerAsync(new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomerAttributes
            {
                FirstName = "Demo",
                LastName = "User",
                Email = "demo@example.test",
                Reference = "eshop-web:user"
            }
        }, CancellationToken.None);

        Assert.AreEqual(42, customer.Id);
        Assert.AreEqual("POST", handler.Method);
        Assert.AreEqual("https://test-site.chargify.com/customers.json", handler.Uri);
        StringAssert.Contains(handler.Body, "\"customer\":{");
        StringAssert.Contains(handler.Body, "\"reference\":\"eshop-web:user\"");
    }

    [TestMethod]
    public async Task LookupReturnsNullOnNotFound()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent(string.Empty)
        });
        var client = CreateClient(handler);

        Assert.IsNull(await client.FindSubscriptionByReferenceAsync("missing", CancellationToken.None));
        Assert.AreEqual("https://test-site.chargify.com/subscriptions/lookup.json?reference=missing", handler.Uri);
    }

    [TestMethod]
    public async Task ParsesSpecErrorList()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}", Encoding.UTF8, "application/json")
        });
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsExceptionAsync<MaxioApiException>(() =>
            client.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest(), CancellationToken.None));

        Assert.AreEqual(422, exception.StatusCode);
        Assert.AreEqual("Reference: must be unique - that value has been taken.", exception.Errors[0]);
    }

    private static MaxioClient CreateClient(RecordingHandler handler, MaxioSettings? settings = null)
    {
        var httpClient = new HttpClient(handler);
        return new MaxioClient(
            httpClient,
            Options.Create(settings ?? new MaxioSettings
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = "plans"
            }),
            NullLogger<MaxioClient>.Instance);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public string? Uri { get; private set; }
        public string? Method { get; private set; }
        public string? Authorization { get; private set; }
        public string? Accept { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri?.ToString();
            Method = request.Method.Method;
            Authorization = request.Headers.Authorization?.ToString();
            Accept = string.Join(",", request.Headers.Accept);
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            return _respond(request);
        }
    }
}
