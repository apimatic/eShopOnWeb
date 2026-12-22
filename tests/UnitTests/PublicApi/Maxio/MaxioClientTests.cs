using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Maxio;

public class MaxioClientTests
{
    private static MaxioClient CreateClient(StubHttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new System.Uri("https://acme.chargify.com/")
        };

        return new MaxioClient(httpClient, Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "acme"
        }));
    }

    [Fact]
    public async Task FindCustomerByReference_ReturnsNullOn404()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(HttpStatusCode.NotFound, ""));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("missing-ref");

        Assert.Null(customer);
        Assert.Contains("customers/lookup.json?reference=missing-ref", handler.RequestUris.Single());
    }

    [Fact]
    public async Task FindCustomerByReference_ParsesEnvelope()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(HttpStatusCode.OK,
            """{"customer":{"id":42,"first_name":"Jane","last_name":"Doe","email":"jane@example.com","reference":"eshop-jane"}}"""));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("eshop-jane");

        Assert.NotNull(customer);
        Assert.Equal(42, customer!.Id);
        Assert.Equal("eshop-jane", customer.Reference);
    }

    [Fact]
    public async Task CreateCustomer_ParsesCreatedEnvelope()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("customers.json", request.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.Json(HttpStatusCode.Created,
                """{"customer":{"id":7,"reference":"eshop-jane"}}""");
        });
        var client = CreateClient(handler);

        var customer = await client.CreateCustomerAsync("Jane", "Doe", "jane@example.com", "eshop-jane");

        Assert.Equal(7, customer.Id);
        Assert.Equal("eshop-jane", customer.Reference);
    }

    [Fact]
    public async Task CreateCustomer_DuplicateReference_ResolvesExistingCustomer()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
                    """{"errors":["Reference: must be unique - that value has been taken."]}""");
            }

            return StubHttpMessageHandler.Json(HttpStatusCode.OK,
                """{"customer":{"id":9,"reference":"eshop-jane"}}""");
        });
        var client = CreateClient(handler);

        var customer = await client.CreateCustomerAsync("Jane", "Doe", "jane@example.com", "eshop-jane");

        Assert.Equal(9, customer.Id);
        // The lost race must resolve via the lookup endpoint, not throw.
        Assert.Contains(handler.RequestUris, u => u.Contains("customers/lookup.json"));
    }

    [Fact]
    public async Task CreateCustomer_NonDuplicateError_ThrowsMaxioApiException()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":["Email: is invalid"]}"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateCustomerAsync("Jane", "Doe", "bad", "eshop-jane"));

        Assert.Equal(422, exception.StatusCode);
        Assert.False(exception.IsDuplicateReference);
    }

    [Fact]
    public async Task CreateSubscription_SendsRemittanceCollectionAndParsesEnvelope()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.EndsWith("subscriptions.json", request.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.Json(HttpStatusCode.Created,
                """{"subscription":{"id":55,"state":"active","reference":"eshop-jane-eshop-pro","product_price_in_cents":29900,"payment_collection_method":"remittance","product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","interval":1,"interval_unit":"month"}}}""");
        });
        var client = CreateClient(handler);

        var subscription = await client.CreateSubscriptionAsync("eshop-jane", "eshop-pro", "eshop-jane-eshop-pro");

        Assert.Equal(55, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("remittance", subscription.PaymentCollectionMethod);
        Assert.Equal("eshop-pro", subscription.Product!.Handle);
    }

    [Fact]
    public async Task CreateSubscription_DuplicateReference_ResolvesExistingSubscription()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Post)
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
                    """{"errors":["Reference: must be unique - that value has been taken."]}""");
            }

            return StubHttpMessageHandler.Json(HttpStatusCode.OK,
                """{"subscription":{"id":56,"state":"active","reference":"eshop-jane-eshop-pro"}}""");
        });
        var client = CreateClient(handler);

        var subscription = await client.CreateSubscriptionAsync("eshop-jane", "eshop-pro", "eshop-jane-eshop-pro");

        Assert.Equal(56, subscription.Id);
        Assert.Contains(handler.RequestUris, u => u.Contains("subscriptions/lookup.json"));
    }

    [Fact]
    public async Task ListCustomerSubscriptions_ParsesEnvelopes()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.EndsWith("customers/42/subscriptions.json", request.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.Json(HttpStatusCode.OK,
                """[{"subscription":{"id":1,"state":"active"}},{"subscription":{"id":2,"state":"canceled"}}]""");
        });
        var client = CreateClient(handler);

        var subscriptions = await client.ListCustomerSubscriptionsAsync(42);

        Assert.Equal(2, subscriptions.Count);
        Assert.Equal("active", subscriptions[0].State);
        Assert.Equal("canceled", subscriptions[1].State);
    }

    [Fact]
    public async Task GetFamilyProducts_ParsesEnvelopes()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.EndsWith("product_families/3/products.json", request.RequestUri!.AbsolutePath);
            return StubHttpMessageHandler.Json(HttpStatusCode.OK,
                """[{"product":{"id":10,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""");
        });
        var client = CreateClient(handler);

        var products = await client.GetFamilyProductsAsync(3);

        Assert.Single(products);
        Assert.Equal("eshop-pro", products[0].Handle);
        Assert.Equal(29900, products[0].PriceInCents);
    }

    [Fact]
    public async Task ApiError_StatusAndErrorsArePreserved()
    {
        var handler = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(HttpStatusCode.UnprocessableEntity,
            """{"errors":"The customer could not be deleted because there are subscriptions associated with this account."}"""));
        var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.ListCustomerSubscriptionsAsync(1));

        Assert.Equal(422, exception.StatusCode);
        Assert.Single(exception.Errors);
        Assert.Contains("subscriptions associated", exception.Errors[0]);
    }
}