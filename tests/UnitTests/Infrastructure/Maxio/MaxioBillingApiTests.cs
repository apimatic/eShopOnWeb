using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioBillingApiTests
{
    private static (MaxioBillingApi Api, FakeHttpMessageHandler Handler) CreateApi()
    {
        var handler = new FakeHttpMessageHandler();
        var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://test-site.chargify.com")
        };
        return (new MaxioBillingApi(client), handler);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string body) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    [Fact]
    public async Task FindCustomerByReference_MissingCustomer_ReturnsNull()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.NotFound, string.Empty));

        var customer = await api.FindCustomerByReferenceAsync("no-such-reference");

        Assert.Null(customer);
    }

    [Fact]
    public async Task FindCustomerByReference_Found_ReturnsCustomer()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.OK,
            """{"customer":{"id":42,"reference":"user-1","first_name":"User","last_name":"One","email":"user-1@example.com"}}"""));

        var customer = await api.FindCustomerByReferenceAsync("user-1");

        Assert.NotNull(customer);
        Assert.Equal(42, customer!.Id);
        Assert.Equal("user-1", customer.Reference);
    }

    [Fact]
    public async Task CreateCustomer_SendsReferenceAndParsesResponse()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(body);
            Assert.Equal("user-1", document.RootElement.GetProperty("customer").GetProperty("reference").GetString());
            return JsonResponse(HttpStatusCode.Created,
                """{"customer":{"id":43,"reference":"user-1","first_name":"User","last_name":"One","email":"user-1@example.com"}}""");
        });

        var customer = await api.CreateCustomerAsync(new MaxioCustomerCreate
        {
            FirstName = "User",
            LastName = "One",
            Email = "user-1@example.com",
            Reference = "user-1"
        });

        Assert.Equal(43, customer.Id);
    }

    [Fact]
    public async Task CreateCustomer_DuplicateReference_ThrowsWithUpstreamMessage()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.UnprocessableEntity,
            """{"errors":["Reference: must be unique - that value has been taken."]}"""));

        var exception = await Assert.ThrowsAsync<BillingApiException>(() => api.CreateCustomerAsync(new MaxioCustomerCreate
        {
            FirstName = "User",
            LastName = "One",
            Email = "user-1@example.com",
            Reference = "user-1"
        }));

        Assert.Equal(422, exception.UpstreamStatusCode);
        Assert.Contains("must be unique", exception.Message);
    }

    [Fact]
    public async Task CreateSubscription_RejectedForAuth_ThrowsCredentialsHint()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.Unauthorized, """{"errors":["invalid credentials"]}"""));

        var exception = await Assert.ThrowsAsync<BillingApiException>(() => api.CreateSubscriptionAsync(
            new MaxioSubscriptionCreate { ProductHandle = "eshop-pro", CustomerId = 1 },
            uniquenessToken: null));

        Assert.Equal(401, exception.UpstreamStatusCode);
        Assert.Contains("credentials", exception.Message);
    }

    [Fact]
    public async Task ListProductFamilyProducts_ParsesWrappedItems()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.OK,
            """[{"product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false,"taxable":false}},{"product":{"id":2,"handle":"basic-plan","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}}]"""));

        var products = await api.ListProductFamilyProductsAsync("eshop-subscribe");

        Assert.Equal(2, products.Count);
        Assert.Equal("eshop-pro", products[0].Handle);
        Assert.Equal(29900, products[0].PriceInCents);

        // The family is addressed by handle, not by numeric id.
        Assert.Equal(
            "/product_families/handle:eshop-subscribe/products.json",
            handler.Requests[0].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task ListCustomerSubscriptions_ParsesWrappedArray()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.OK,
            """[{"subscription":{"id":900,"state":"active","product_price_in_cents":29900,"payment_collection_method":"remittance","current_period_ends_at":"2027-01-21T14:51:14+05:00","product":{"id":1,"handle":"eshop-pro","name":"Pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}]"""));

        var subscriptions = await api.ListCustomerSubscriptionsAsync(42);

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(900, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.Product!.Handle);
        Assert.NotNull(subscription.CurrentPeriodEndsAt);
    }

    [Fact]
    public async Task ListCustomerSubscriptions_ParsesBareArrayAndObjectEnvelope()
    {
        var (api, handler) = CreateApi();

        // Bare array of subscription objects.
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.OK,
            """[{"id":901,"state":"active","product":{"id":1,"handle":"eshop-pro","name":"Pro"}}]"""));
        var bare = await api.ListCustomerSubscriptionsAsync(42);
        Assert.Single(bare);
        Assert.Equal(901, bare[0].Id);

        // Object envelope with a "subscriptions" array.
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.OK,
            """{"subscriptions":[{"subscription":{"id":902,"state":"canceled"}}]}"""));
        var enveloped = await api.ListCustomerSubscriptionsAsync(42);
        Assert.Single(enveloped);
        Assert.Equal("canceled", enveloped[0].State);
    }

    [Fact]
    public async Task CreateSubscription_SendsUniquenessTokenAsSiblingOfSubscription()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var document = JsonDocument.Parse(body);
            Assert.Equal("eshop-pro", document.RootElement.GetProperty("subscription").GetProperty("product_handle").GetString());
            Assert.Equal("remittance", document.RootElement.GetProperty("subscription").GetProperty("payment_collection_method").GetString());
            Assert.Equal("token-123", document.RootElement.GetProperty("uniqueness_token").GetString());
            return JsonResponse(HttpStatusCode.Created, """{"subscription":{"id":950,"state":"active"}}""");
        });

        var subscription = await api.CreateSubscriptionAsync(
            new MaxioSubscriptionCreate
            {
                ProductHandle = "eshop-pro",
                CustomerId = 42,
                PaymentCollectionMethod = "remittance"
            },
            "token-123");

        Assert.Equal(950, subscription.Id);
    }

    [Fact]
    public async Task RateLimitedRequest_IsRetried()
    {
        var (api, handler) = CreateApi();
        handler.Responses.Enqueue(_ =>
        {
            var response = JsonResponse((HttpStatusCode)429, """{"errors":["throttled"]}""");
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(1));
            return response;
        });
        handler.Responses.Enqueue(_ => JsonResponse(HttpStatusCode.OK,
            """{"customer":{"id":44,"reference":"user-1"}}"""));

        var customer = await api.FindCustomerByReferenceAsync("user-1");

        Assert.NotNull(customer);
        Assert.Equal(44, customer!.Id);
        Assert.Equal(2, handler.Requests.Count);
    }

    private class FakeHttpMessageHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses { get; } = new();
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Responses.Dequeue()(request));
        }
    }
}