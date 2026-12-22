using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// Contract tests for <see cref="MaxioClient"/>: base URL derivation, the
/// Basic authentication scheme, request shapes and response/error parsing,
/// all per the Maxio OpenAPI specification.
/// </summary>
public class MaxioClientTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> RequestBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            return _responder(request);
        }
    }

    private static (MaxioClient Client, StubHandler Handler) CreateClient(
        MaxioOptions options,
        Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        var handler = new StubHandler(responder);
        var httpClient = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://placeholder.invalid/"),
        };

        var client = new MaxioClient(httpClient, Options.Create(options), NullLogger<MaxioClient>.Instance);
        return (client, handler);
    }

    private static HttpResponseMessage Json(string body, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };

    private static MaxioOptions DefaultOptions() => new()
    {
        ApiKey = "test-api-key",
        Subdomain = "test-site",
        ProductFamilyHandle = "test-family",
    };

    [Fact]
    public async Task ListProductsRequestsSpecPagedEndpointAndParsesEnvelope()
    {
        var (client, handler) = CreateClient(DefaultOptions(), _ => Json(
            """
            [{"product":{"id":7130999,"name":"Pro Plan","handle":"eshop-pro","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","initial_charge_in_cents":null,"trial_price_in_cents":null,"trial_interval":null,"trial_interval_unit":null,"taxable":false,"archived_at":null,"product_family":{"id":3026731,"name":"eShopSubscribe","handle":"test-family"}}}]
            """));

        var products = await client.ListProductsAsync(2, 100);

        var request = handler.Requests.Single();
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://test-site.chargify.com/products.json?page=2&per_page=100", request.RequestUri!.ToString());
        Assert.Single(products);
        Assert.Equal("eshop-pro", products[0].Handle);
        Assert.Equal(29900, products[0].PriceInCents);
        Assert.Equal("test-family", products[0].ProductFamily?.Handle);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var options = DefaultOptions();
        options.Subdomain = null;
        options.BaseUrl = "https://billing.example.com/ab/";

        var (client, handler) = CreateClient(options, _ => Json("[]"));

        await client.ListProductsAsync(1, 100);

        Assert.Equal("https://billing.example.com/ab/products.json?page=1&per_page=100", handler.Requests.Single().RequestUri!.ToString());
    }

    [Fact]
    public async Task RequestsUseBasicAuthWithApiKeyAndPasswordX()
    {
        var (client, handler) = CreateClient(DefaultOptions(), _ => Json("[]"));

        await client.ListProductsAsync(1, 100);

        var authorization = handler.Requests.Single().Headers.Authorization;
        Assert.NotNull(authorization);
        Assert.Equal("Basic", authorization!.Scheme);

        var expected = Convert.ToBase64String(Encoding.ASCII.GetBytes("test-api-key:x"));
        Assert.Equal(expected, authorization.Parameter);
    }

    [Fact]
    public async Task LookupCustomerReturnsNullOnNotFound()
    {
        var (client, handler) = CreateClient(DefaultOptions(), _ => new HttpResponseMessage(HttpStatusCode.NotFound));

        var customer = await client.FindCustomerByReferenceAsync("eshop-user-1");

        Assert.Null(customer);
        var request = handler.Requests.Single();
        Assert.Equal("https://test-site.chargify.com/customers/lookup.json?reference=eshop-user-1", request.RequestUri!.ToString());
    }

    [Fact]
    public async Task LookupCustomerParsesResponse()
    {
        var (client, _) = CreateClient(DefaultOptions(), _ => Json(
            """
            {"customer":{"id":14126091,"first_name":"Demouser","last_name":"Demouser","email":"demouser@microsoft.com","reference":"eshop-user-1","created_at":"2026-12-01T10:00:00-05:00","updated_at":"2026-12-01T10:00:00-05:00"}}
            """));

        var customer = await client.FindCustomerByReferenceAsync("eshop-user-1");

        Assert.NotNull(customer);
        Assert.Equal(14126091, customer!.Id);
        Assert.Equal("eshop-user-1", customer.Reference);
    }

    [Fact]
    public async Task CreateCustomerPostsSpecShapedBody()
    {
        var (client, handler) = CreateClient(DefaultOptions(), _ => Json(
            """
            {"customer":{"id":77,"first_name":"Demouser","last_name":"Demouser","email":"demouser@microsoft.com","reference":"eshop-user-1"}}
            """));

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer
            {
                FirstName = "Demouser",
                LastName = "Demouser",
                Email = "demouser@microsoft.com",
                Reference = "eshop-user-1",
            },
        };

        var customer = await client.CreateCustomerAsync(request);

        var sent = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://test-site.chargify.com/customers.json", sent.RequestUri!.ToString());

        using var document = System.Text.Json.JsonDocument.Parse(handler.RequestBodies.Single());
        var customerNode = document.RootElement.GetProperty("customer");
        Assert.Equal("Demouser", customerNode.GetProperty("first_name").GetString());
        Assert.Equal("eshop-user-1", customerNode.GetProperty("reference").GetString());

        Assert.Equal(77, customer.Id);
    }

    [Fact]
    public async Task CreateCustomerConflictSurfacesAsApiExceptionWithErrors()
    {
        var (client, _) = CreateClient(DefaultOptions(), _ => Json(
            """
            {"errors":["Reference has already been taken."]}
            """,
            HttpStatusCode.UnprocessableEntity));

        var request = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCreateCustomer { FirstName = "A", LastName = "B", Email = "a@b.c", Reference = "ref" },
        };

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() => client.CreateCustomerAsync(request));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.Contains("Reference has already been taken.", exception.Errors);
    }

    [Fact]
    public async Task CreateSubscriptionPostsSpecShapedBody()
    {
        var (client, handler) = CreateClient(DefaultOptions(), _ => Json(
            """
            {"subscription":{"id":15236915,"state":"active","product_handle":"eshop-pro","next_assessment_at":"2027-01-15T14:48:10-05:00","current_period_ends_at":"2027-01-15T14:48:10-05:00","product":{"id":7130999,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
            """,
            HttpStatusCode.Created));

        var request = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscription
            {
                ProductHandle = "eshop-pro",
                CustomerId = 42,
                PaymentCollectionMethod = "remittance",
            },
        };

        var subscription = await client.CreateSubscriptionAsync(request);

        var sent = handler.Requests.Single();
        Assert.Equal(HttpMethod.Post, sent.Method);
        Assert.Equal("https://test-site.chargify.com/subscriptions.json", sent.RequestUri!.ToString());

        using var document = System.Text.Json.JsonDocument.Parse(handler.RequestBodies.Single());
        var subscriptionNode = document.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", subscriptionNode.GetProperty("product_handle").GetString());
        Assert.Equal(42, subscriptionNode.GetProperty("customer_id").GetInt64());
        Assert.Equal("remittance", subscriptionNode.GetProperty("payment_collection_method").GetString());

        Assert.Equal(15236915, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.Product?.Handle);
    }

    [Fact]
    public async Task ListCustomerSubscriptionsRequestsCustomerScopedEndpoint()
    {
        var (client, handler) = CreateClient(DefaultOptions(), _ => Json(
            """
            [{"subscription":{"id":1,"state":"active","product":{"id":7,"name":"Pro Plan","handle":"eshop-pro","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}]
            """));

        var subscriptions = await client.ListCustomerSubscriptionsAsync(100);

        var request = handler.Requests.Single();
        Assert.Equal("https://test-site.chargify.com/customers/100/subscriptions.json", request.RequestUri!.ToString());
        Assert.Single(subscriptions);
        Assert.Equal("eshop-pro", subscriptions[0].Product?.Handle);
    }

    [Fact]
    public async Task MapShapedErrorsAreParsedWithFieldNames()
    {
        var (client, _) = CreateClient(DefaultOptions(), _ => Json(
            """
            {"errors":{"customer":["can't be blank","is invalid"]}}
            """,
            HttpStatusCode.UnprocessableEntity));

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.FindCustomerByReferenceAsync("x"));

        Assert.Contains("customer: can't be blank", exception.Errors);
        Assert.Contains("customer: is invalid", exception.Errors);
    }

    [Fact]
    public async Task UnconfiguredClientFailsWithActionableError()
    {
        // API key present but no base URL source: the error must name the keys.
        var (client, _) = CreateClient(new MaxioOptions { ApiKey = "test-api-key" }, _ => Json("[]"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListProductsAsync(1, 100));

        Assert.Contains("Maxio", exception.Message);
        Assert.Contains("Maxio:BaseUrl", exception.Message);
        Assert.Contains("Maxio:Subdomain", exception.Message);
    }
}