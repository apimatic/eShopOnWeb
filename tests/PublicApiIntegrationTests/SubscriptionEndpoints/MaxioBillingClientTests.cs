using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingClientTests
{
    [TestMethod]
    public async Task UsesConfiguredBaseUrlOverrideAndBasicAuth()
    {
        HttpRequestMessage? captured = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            captured = request;
            return JsonResponse("""{"customer":{"id":7,"reference":"user@example.com","email":"user@example.com"}}""");
        });
        var settings = new MaxioSettings
        {
            ApiKey = "api-key",
            Subdomain = "ignored-subdomain",
            BaseUrl = "https://billing.example.test/custom-base"
        };
        var client = new MaxioBillingClient(
            new HttpClient(handler),
            Options.Create(settings),
            NullLogger<MaxioBillingClient>.Instance);

        var customer = await client.GetCustomerByReferenceAsync("user@example.com");

        Assert.IsNotNull(customer);
        Assert.AreEqual(7, customer!.Id);
        Assert.IsNotNull(captured);
        Assert.AreEqual("billing.example.test", captured!.RequestUri!.Host);
        Assert.AreEqual("/custom-base/customers/lookup.json", captured.RequestUri.AbsolutePath);
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("api-key:X")),
            captured.Headers.Authorization!.ToString());
    }

    [TestMethod]
    public async Task SerializesSubscriptionCreateWithSnakeCaseFields()
    {
        string? requestBody = null;
        var handler = new StubHttpMessageHandler(async request =>
        {
            requestBody = await request.Content!.ReadAsStringAsync();
            return JsonResponse("""{"subscription":{"id":42,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-18T16:58:12+05:00","currency":"USD"}}""");
        });
        var settings = new MaxioSettings
        {
            ApiKey = "api-key",
            Subdomain = "test-subdomain"
        };
        var client = new MaxioBillingClient(
            new HttpClient(handler),
            Options.Create(settings),
            NullLogger<MaxioBillingClient>.Instance);

        var subscription = await client.CreateSubscriptionAsync(new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscriptionAttributes
            {
                ProductHandle = "eshop-pro",
                CustomerId = 123,
                PaymentCollectionMethod = "remittance"
            }
        });

        Assert.AreEqual(42, subscription.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(29900, subscription.ProductPriceInCents);
        Assert.IsNotNull(requestBody);
        StringAssert.Contains(requestBody!, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(requestBody!, "\"customer_id\":123");
        StringAssert.Contains(requestBody!, "\"payment_collection_method\":\"remittance\"");
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
            : this(request => Task.FromResult(handler(request)))
        {
        }

        public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _handler(request);
        }
    }
}
