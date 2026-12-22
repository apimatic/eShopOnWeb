using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioClientTests
{
    private const string ApiKey = "test-api-key";
    private const string Subdomain = "test-site";

    private static (MaxioClient Client, StubMaxioHandler Handler) CreateClient()
    {
        var handler = new StubMaxioHandler();
        var http = new HttpClient(handler) { BaseAddress = new Uri($"https://{Subdomain}.chargify.com") };
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = ApiKey,
            Subdomain = Subdomain,
            ProductFamilyHandle = "eshop-subscribe"
        });
        var client = new MaxioClient(http, options, NullLogger<MaxioClient>.Instance);
        return (client, handler);
    }

    [TestMethod]
    public async Task FindCustomerByReference_ReturnsNull_On404()
    {
        var (client, handler) = CreateClient();
        handler.On("GET /customers/lookup.json", HttpStatusCode.NotFound, "");

        var result = await client.FindCustomerByReferenceAsync("nobody@example.com");

        Assert.IsNull(result);
        var request = handler.Requests.Single();
        Assert.AreEqual("GET", request.Method.Method);
        Assert.AreEqual("/customers/lookup.json", request.Path);
    }

    [TestMethod]
    public async Task FindCustomerByReference_SendsBasicAuthAndParsesEnvelope()
    {
        var (client, handler) = CreateClient();
        handler.On("GET /customers/lookup.json", HttpStatusCode.OK,
            """{"customer":{"id":42,"reference":"user@example.com","email":"user@example.com","first_name":"User","last_name":"Example"}}""");

        var result = await client.FindCustomerByReferenceAsync("user@example.com");

        Assert.IsNotNull(result);
        Assert.AreEqual(42, result!.Id);
        Assert.AreEqual("user@example.com", result.Reference);

        var request = handler.Requests.Single();
        var expected = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($"{ApiKey}:x"));
        Assert.AreEqual($"Basic {expected}", request.Authorization);
    }

    [TestMethod]
    public async Task CreateCustomer_PostsCustomerPayload()
    {
        var (client, handler) = CreateClient();
        handler.On("POST /customers.json", HttpStatusCode.Created,
            """{"customer":{"id":7,"reference":"user@example.com","email":"user@example.com"}}""");

        var result = await client.CreateCustomerAsync(new MaxioCustomerRequest
        {
            Customer = new MaxioCustomerRequest.CustomerPayload
            {
                FirstName = "User",
                LastName = "Example",
                Email = "user@example.com",
                Reference = "user@example.com"
            }
        });

        Assert.AreEqual(7, result.Id);
        var request = handler.Requests.Single();
        Assert.AreEqual("POST", request.Method.Method);
        Assert.IsNotNull(request.Body);
        StringAssert.Contains(request.Body!, "\"reference\":\"user@example.com\"");
        StringAssert.Contains(request.Body!, "\"email\":\"user@example.com\"");
    }

    [TestMethod]
    public async Task ListProductsForProductFamily_UnwrapsEnvelopeAndStopsPagination()
    {
        var (client, handler) = CreateClient();
        handler.On("GET /product_families/123/products.json", HttpStatusCode.OK,
            """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},{"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]""");

        var products = await client.ListProductsForProductFamilyAsync(123);

        Assert.AreEqual(2, products.Count);
        Assert.AreEqual("eshop-pro", products[0].Handle);
        Assert.AreEqual(29900, products[0].PriceInCents);
        // One page is enough when the batch is smaller than the page size.
        Assert.AreEqual(1, handler.Requests.Count);
    }

    [TestMethod]
    public async Task CreateSubscription_PostsRemittancePayloadAndParsesSubscription()
    {
        var (client, handler) = CreateClient();
        handler.On("POST /subscriptions.json", HttpStatusCode.Created,
            """{"subscription":{"id":99,"state":"active","next_assessment_at":"2027-01-22T15:04:23+05:00","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}""");

        var result = await client.CreateSubscriptionAsync(new MaxioSubscriptionRequest
        {
            Subscription = new MaxioSubscriptionRequest.SubscriptionPayload
            {
                CustomerId = 42,
                ProductId = 1,
                Reference = "eshop-user-eshop-pro",
                PaymentCollectionMethod = "remittance"
            }
        });

        Assert.AreEqual(99, result.Id);
        Assert.AreEqual("active", result.State);
        Assert.IsNotNull(result.NextAssessmentAt);
        Assert.AreEqual(
            new DateTimeOffset(2027, 1, 22, 10, 4, 23, TimeSpan.Zero),
            result.NextAssessmentAt.Value.ToUniversalTime());

        var request = handler.Requests.Single();
        Assert.IsNotNull(request.Body);
        StringAssert.Contains(request.Body!, "\"customer_id\":42");
        StringAssert.Contains(request.Body!, "\"product_id\":1");
        StringAssert.Contains(request.Body!, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task NonSuccessStatus_ThrowsMaxioApiExceptionWithParsedErrors()
    {
        var (client, handler) = CreateClient();
        handler.On("POST /subscriptions.json", (HttpStatusCode)422,
            """{"errors":["No payment method was on file for the $299.00 balance"]}""");

        var ex = await Assert.ThrowsExceptionAsync<MaxioApiException>(() => client.CreateSubscriptionAsync(new MaxioSubscriptionRequest()));

        Assert.AreEqual((HttpStatusCode)422, ex.StatusCode);
        StringAssert.Contains(ex.Message, "No payment method was on file");
        Assert.AreEqual("No payment method was on file for the $299.00 balance", ex.Errors.Single());
    }

    [TestMethod]
    public void Validate_ThrowsWhenApiKeyMissing()
    {
        var options = new MaxioOptions { Subdomain = Subdomain, ProductFamilyHandle = "eshop-subscribe" };
        Assert.ThrowsException<InvalidOperationException>(() => options.Validate());
    }

    [TestMethod]
    public void ResolveBaseUrl_PrefersExplicitOverride_ThenDerivesFromSubdomain()
    {
        var derived = new MaxioOptions { Subdomain = "cp-exp-4", ApiKey = "k" };
        Assert.AreEqual("https://cp-exp-4.chargify.com", derived.ResolveBaseUrl().AbsoluteUri.TrimEnd('/'));

        var overridden = new MaxioOptions { Subdomain = "cp-exp-4", BaseUrl = "https://billing.example.com/api", ApiKey = "k" };
        Assert.AreEqual("https://billing.example.com/api", overridden.ResolveBaseUrl().AbsoluteUri.TrimEnd('/'));
    }
}