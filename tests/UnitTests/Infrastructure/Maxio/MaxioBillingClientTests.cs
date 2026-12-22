using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingClientTests
{
    private static MaxioBillingClient CreateClient(FakeHttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://test.chargify.com/") };
        httpClient.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x")));
        return new MaxioBillingClient(httpClient);
    }

    [Fact]
    public async Task FindCustomerByReference_ParsesCustomerEnvelope()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            """{"customer":{"id":42,"first_name":"Demo","last_name":"User","email":"demo@example.com","reference":"demo-user"}}"""));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("demo-user");

        Assert.NotNull(customer);
        Assert.Equal(42, customer!.Id);
        Assert.Equal("demo-user", customer.Reference);
        Assert.Equal("demo@example.com", customer.Email);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/customers/lookup.json", request.RequestUri!.AbsolutePath);
        Assert.Equal("demo-user", Assert.Single(ParseQuery(request.RequestUri), q => q.StartsWith("reference=", StringComparison.Ordinal)).Split('=')[1]);
    }

    [Fact]
    public async Task FindCustomerByReference_ReturnsNullOn404()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.NotFound());
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("nobody");

        Assert.Null(customer);
    }

    [Fact]
    public async Task EnsureCustomer_ReusesExistingCustomerWithoutPosting()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            """{"customer":{"id":7,"reference":"demo-user","email":"demo@example.com"}}"""));
        var client = CreateClient(handler);

        var customer = await client.EnsureCustomerAsync("demo-user", "demo@example.com", "Demo", "User");

        Assert.Equal(7, customer.Id);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
    }

    [Fact]
    public async Task EnsureCustomer_CreatesCustomerWhenLookupMisses()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.Method == HttpMethod.Get
                ? FakeHttpMessageHandler.NotFound()
                : FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """{"customer":{"id":8,"reference":"demo-user","email":"demo@example.com"}}"""));
        var client = CreateClient(handler);

        var customer = await client.EnsureCustomerAsync("demo-user", "demo@example.com", "Demo", "User");

        Assert.Equal(8, customer.Id);
        Assert.Equal(2, handler.Requests.Count);
        var post = handler.Requests.Single(r => r.Method == HttpMethod.Post);
        Assert.Equal("/customers.json", post.RequestUri!.AbsolutePath);
        var postBody = handler.RequestBodies[handler.Requests.IndexOf(post)];
        Assert.Contains("\"first_name\":\"Demo\"", postBody);
        Assert.Contains("\"reference\":\"demo-user\"", postBody);
    }

    [Fact]
    public async Task EnsureCustomer_ResolvesConcurrentCreateByReLookingUp()
    {
        var postCount = 0;
        var handler = new FakeHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                postCount++;
                // A concurrent request won the reference-uniqueness race.
                return FakeHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
                    """{"errors":["Reference has already been taken"]}""");
            }

            // First lookup misses; the re-lookup after the 422 finds the customer.
            return postCount == 0
                ? FakeHttpMessageHandler.NotFound()
                : FakeHttpMessageHandler.Json(HttpStatusCode.OK, """{"customer":{"id":9,"reference":"demo-user"}}""");
        });
        var client = CreateClient(handler);

        var customer = await client.EnsureCustomerAsync("demo-user", "demo@example.com", "Demo", "User");

        Assert.Equal(9, customer.Id);
        // Exactly one create was attempted; the 422 race was resolved by re-looking the customer up.
        Assert.Equal(1, postCount);
    }

    [Fact]
    public async Task ListProducts_FollowsPagination()
    {
        var handler = new FakeHttpMessageHandler(request =>
        {
            // "&page=2" — not "page=2", which would also match inside "per_page=200".
            var isSecondPage = request.RequestUri!.Query.Contains("&page=2", StringComparison.Ordinal);
            var json = isSecondPage
                ? "[]"
                : """[{"product":{"id":1,"name":"Pro","handle":"eshop-pro","product_family":{"id":10,"handle":"eshop-subscribe"}}}]""";
            return FakeHttpMessageHandler.Json(HttpStatusCode.OK, json);
        });
        var client = CreateClient(handler);

        var products = await client.ListProductsAsync();

        Assert.Single(products);
        Assert.Equal("eshop-pro", products[0].Handle);
        // A short first page ends pagination without a second request.
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/products.json", request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task GetProductByHandle_ReturnsProductAndNullOn404()
    {
        var handler = new FakeHttpMessageHandler(request =>
            request.RequestUri!.AbsolutePath.Contains("eshop-pro", StringComparison.Ordinal)
                ? FakeHttpMessageHandler.Json(HttpStatusCode.OK,
                    """{"product":{"id":55,"name":"Pro Plan","handle":"eshop-pro"}}""")
                : FakeHttpMessageHandler.NotFound());
        var client = CreateClient(handler);

        var product = await client.GetProductByHandleAsync("eshop-pro");
        Assert.NotNull(product);
        Assert.Equal(55, product!.Id);

        var missing = await client.GetProductByHandleAsync("no-such-plan");
        Assert.Null(missing);
    }

    [Fact]
    public async Task ListCustomerSubscriptions_ParsesEnvelopeArray()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.OK,
            """[{"subscription":{"id":1,"state":"active"}},{"subscription":{"id":2,"state":"canceled"}}]"""));
        var client = CreateClient(handler);

        var subscriptions = await client.ListCustomerSubscriptionsAsync(42);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("/customers/42/subscriptions.json", request.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task CreateSubscription_SendsSpecShapedBodyAndParsesResponse()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.Created,
            """{"subscription":{"id":101,"state":"active","product_price_in_cents":29900,"next_assessment_at":"2027-01-23T00:00:00-05:00","product":{"id":55,"name":"Pro Plan","handle":"eshop-pro"}}}"""));
        var client = CreateClient(handler);

        var subscription = await client.CreateSubscriptionAsync(new MaxioSubscriptionInput
        {
            CustomerId = 42,
            ProductHandle = "eshop-pro"
        });

        Assert.Equal(101, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal(29900, subscription.ProductPriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.FromHours(-5)), subscription.NextAssessmentAt);
        Assert.Equal("eshop-pro", subscription.Product?.Handle);

        var post = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("/subscriptions.json", post.RequestUri!.AbsolutePath);
        var body = Assert.Single(handler.RequestBodies);
        Assert.Contains("\"customer_id\":42", body);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", body);
    }

    [Fact]
    public async Task ApiError_ParsesFlatErrorList()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":["First name: cannot be blank.","Email address: cannot be blank."]}"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateSubscriptionAsync(new MaxioSubscriptionInput { CustomerId = 1 }));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("First name: cannot be blank.", exception.Errors);
        Assert.Contains("Email address: cannot be blank.", exception.Errors);
        Assert.Contains("cannot be blank", exception.Message);
    }

    [Fact]
    public async Task ApiError_ParsesErrorMap()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":{"customer":["can't be blank"]}}"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateSubscriptionAsync(new MaxioSubscriptionInput { CustomerId = 1 }));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("customer: can't be blank", exception.Errors);
    }

    [Fact]
    public async Task UnconfiguredClient_ThrowsConfigurationException()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(HttpStatusCode.OK, "{}"));
        var httpClient = new HttpClient(handler); // no BaseAddress, no auth header
        var client = new MaxioBillingClient(httpClient);

        await Assert.ThrowsAsync<MaxioConfigurationException>(() => client.ListProductsAsync());
    }

    private static string[] ParseQuery(Uri uri)
        => uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
}