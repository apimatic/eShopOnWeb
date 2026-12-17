using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.SubscriptionEndpoints;

public class MaxioClientTests
{
    [Fact]
    public async Task ListProductsForFamilyUsesSubdomainBaseUrlAndBasicAuth()
    {
        var handler = new StubHandler(_ => JsonResponse("[{\"product\":{\"id\":1,\"name\":\"Pro Plan\",\"handle\":\"pro-plan\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]"));
        var client = CreateClient(handler, subdomain: "test-site");

        var products = await client.ListProductsForFamilyAsync("test-family");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.StartsWith("https://test-site.chargify.com/product_families/", request.RequestUri!.AbsoluteUri);
        Assert.Contains("products.json", request.RequestUri.AbsoluteUri);
        Assert.Contains("test-family", request.RequestUri.AbsoluteUri);
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal(
            Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")),
            request.Headers.Authorization.Parameter);

        var product = Assert.Single(products);
        Assert.Equal("pro-plan", product.Handle);
        Assert.Equal(29900, product.PriceInCents);
        Assert.False(product.RequireCreditCard);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var handler = new StubHandler(_ => JsonResponse("{\"customer\":{\"id\":42,\"reference\":\"eshop-user:alice\"}}"));
        var client = CreateClient(handler, baseUrl: "https://billing.example.test/custom-base/");

        var customer = await client.FindCustomerByReferenceAsync("eshop-user:alice");

        var request = Assert.Single(handler.Requests);
        Assert.StartsWith("https://billing.example.test/custom-base/customers/lookup.json", request.RequestUri!.AbsoluteUri);
        Assert.Contains("reference=eshop-user%3Aalice", request.RequestUri.AbsoluteUri);
        Assert.Equal(42, customer!.Id);
    }

    [Fact]
    public async Task FindCustomerReturnsNullOnNotFound()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("missing");

        Assert.Null(customer);
    }

    [Fact]
    public async Task CreateSubscriptionSendsSpecRequestAndParsesResponse()
    {
        var handler = new StubHandler(_ => JsonResponse(
            "{\"subscription\":{\"id\":99,\"state\":\"active\",\"reference\":\"eshop-sub:alice:pro-plan\",\"product_price_in_cents\":29900,\"current_period_ends_at\":\"2027-01-17T15:28:07+05:00\",\"payment_collection_method\":\"remittance\",\"customer\":{\"id\":42},\"product\":{\"id\":1,\"name\":\"Pro Plan\",\"handle\":\"pro-plan\"}}}",
            HttpStatusCode.Created));
        var client = CreateClient(handler);

        var subscription = await client.CreateSubscriptionAsync(new MaxioCreateSubscriptionInput
        {
            CustomerId = 42,
            ProductHandle = "pro-plan",
            Reference = "eshop-sub:alice:pro-plan",
            PaymentCollectionMethod = "remittance"
        });

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/subscriptions.json", request.RequestUri!.AbsoluteUri);

        using var payload = JsonDocument.Parse(handler.Bodies.Single());
        var subscriptionElement = payload.RootElement.GetProperty("subscription");
        Assert.Equal(42, subscriptionElement.GetProperty("customer_id").GetInt32());
        Assert.Equal("pro-plan", subscriptionElement.GetProperty("product_handle").GetString());
        Assert.Equal("eshop-sub:alice:pro-plan", subscriptionElement.GetProperty("reference").GetString());
        Assert.Equal("remittance", subscriptionElement.GetProperty("payment_collection_method").GetString());

        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(29900, subscription.ProductPriceInCents);
    }

    [Fact]
    public async Task NonSuccessResponseThrowsMaxioApiExceptionWithErrors()
    {
        var handler = new StubHandler(_ => JsonResponse(
            "{\"errors\":[\"Name: cannot be blank.\",\"Email: is invalid.\"]}",
            HttpStatusCode.UnprocessableEntity));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() =>
            client.CreateCustomerAsync(new MaxioCustomerInput
            {
                FirstName = "Alice",
                LastName = "Customer",
                Email = "alice@example.com"
            }));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Name: cannot be blank.", exception.Errors);
        Assert.Contains("Email: is invalid.", exception.Errors);
    }

    private static MaxioClient CreateClient(StubHandler handler, string subdomain = "site", string baseUrl = "")
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = subdomain,
            ProductFamilyHandle = "test-family",
            BaseUrl = baseUrl
        });

        return new MaxioClient(new HttpClient(handler), options, Substitute.For<ILogger<MaxioClient>>());
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();

        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
            return _responder(request);
        }
    }
}
