using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;
using Microsoft.Extensions.Logging;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Verifies MaxioGateway against the shapes defined by the Maxio OpenAPI
/// specification: request paths/queries, wrapped JSON bodies, 404-as-null
/// lookups, error-model translation, and pagination.
/// </summary>
public class MaxioGatewayTests
{
    private readonly FakeHandler _handler = new();
    private readonly MaxioGateway _gateway;

    public MaxioGatewayTests()
    {
        var httpClient = new HttpClient(_handler) { BaseAddress = new Uri("https://test-site.chargify.com") };
        _gateway = new MaxioGateway(httpClient, Substitute.For<ILogger<MaxioGateway>>());
    }

    [Fact]
    public async Task GetCustomerByReferenceAsync_UsesLookupEndpointAndEncodedReference()
    {
        _handler.RespondWithJson("""{"customer":{"id":555,"reference":"a b","email":"x@example.com"}}""");

        var customer = await _gateway.GetCustomerByReferenceAsync("a b");

        Assert.NotNull(customer);
        Assert.Equal(555, customer!.Id);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/customers/lookup.json?reference=a%20b", request.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task GetCustomerByReferenceAsync_ReturnsNull_On404()
    {
        _handler.RespondWithJson("""{"errors":["Not found"]}""", HttpStatusCode.NotFound);

        var customer = await _gateway.GetCustomerByReferenceAsync("missing");

        Assert.Null(customer);
    }

    [Fact]
    public async Task CreateCustomerAsync_PostsWrappedCustomerBody()
    {
        _handler.RespondWithJson("""{"customer":{"id":556,"reference":"ref-1"}}""", HttpStatusCode.OK);

        var customer = await _gateway.CreateCustomerAsync(new MaxioCustomer
        {
            Reference = "ref-1",
            FirstName = "Demo",
            LastName = "User",
            Email = "demo@example.com",
            Organization = "eShopOnWeb"
        });

        Assert.Equal(556, customer.Id);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/customers.json", request.RequestUri!.AbsolutePath);
        Assert.Equal("application/json; charset=utf-8", request.Content!.Headers.ContentType!.ToString());

        var body = await request.Content.ReadAsStringAsync();
        Assert.Contains("\"reference\":\"ref-1\"", body);
        Assert.Contains("\"first_name\":\"Demo\"", body);
        Assert.Contains("\"last_name\":\"User\"", body);
        // Null properties must be omitted (spec request allows optional fields only).
        Assert.DoesNotContain("\"id\":", body);
        Assert.DoesNotContain("\"created_at\":", body);
    }

    [Fact]
    public async Task CreateCustomerAsync_ThrowsWithParsedErrors_On422()
    {
        _handler.RespondWithJson("""{"errors":["Reference has already been taken."]}""", HttpStatusCode.UnprocessableEntity);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(async () =>
            await _gateway.CreateCustomerAsync(new MaxioCustomer { Reference = "dup" }));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Reference has already been taken.", exception.Errors);
    }

    [Fact]
    public async Task CreateCustomerAsync_ParsesMappedErrorModel()
    {
        _handler.RespondWithJson("""{"errors":{"customer":"can't be blank"}}""", HttpStatusCode.UnprocessableEntity);

        var exception = await Assert.ThrowsAsync<MaxioApiException>(async () =>
            await _gateway.CreateCustomerAsync(new MaxioCustomer { Reference = "dup" }));

        Assert.Contains("can't be blank", exception.Errors);
    }

    [Fact]
    public async Task FindSubscriptionByReferenceAsync_ReturnsNull_On404_AndUnwrapsOn200()
    {
        _handler.RespondWithJson("""{"errors":["Not found"]}""", HttpStatusCode.NotFound);
        Assert.Null(await _gateway.FindSubscriptionByReferenceAsync("nope"));

        _handler.RespondWithJson("""{"subscription":{"id":9001,"state":"active"}}""");
        var subscription = await _gateway.FindSubscriptionByReferenceAsync("yes");
        Assert.NotNull(subscription);
        Assert.Equal(9001, subscription!.Id);
        Assert.Equal("active", subscription.State);
    }

    [Fact]
    public async Task CreateSubscriptionAsync_PostsRequestFieldsAndReturnsSubscription()
    {
        _handler.RespondWithJson("""{"subscription":{"id":9100,"state":"active","product":{"handle":"eshop-pro"}}}""", HttpStatusCode.Created);

        var subscription = await _gateway.CreateSubscriptionAsync(new MaxioSubscription
        {
            ProductHandle = "eshop-pro",
            CustomerId = 555,
            Reference = "eshop-user-eshop-pro"
        });

        Assert.Equal(9100, subscription.Id);
        var request = Assert.Single(_handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/subscriptions.json", request.RequestUri!.AbsolutePath);

        var body = await request.Content!.ReadAsStringAsync();
        Assert.Contains("\"product_handle\":\"eshop-pro\"", body);
        Assert.Contains("\"customer_id\":555", body);
        Assert.Contains("\"reference\":\"eshop-user-eshop-pro\"", body);
    }

    [Fact]
    public async Task ListProductsAsync_PaginatesUntilShortPage()
    {
        var fullPage = string.Join(",", Enumerable.Range(1, 200)
            .Select(i => $"{{\"product\":{{\"id\":{i},\"handle\":\"p{i}\"}}}}"));
        _handler.RespondWithSequence(
            $"[{fullPage}]",
            """[{"product":{"id":201,"handle":"p201"}}]""");

        var products = await _gateway.ListProductsAsync();

        Assert.Equal(201, products.Count);
        Assert.Equal(2, _handler.Requests.Count);
        Assert.Contains("page=1&per_page=200", _handler.Requests[0].RequestUri!.Query);
        Assert.Contains("page=2&per_page=200", _handler.Requests[1].RequestUri!.Query);
    }

    [Fact]
    public async Task ListSubscriptionsAsync_FiltersByCustomerId()
    {
        _handler.RespondWithJson("""[{"subscription":{"id":1,"state":"active"}}]""");

        var subscriptions = await _gateway.ListSubscriptionsAsync(555);

        Assert.Single(subscriptions);
        var request = Assert.Single(_handler.Requests);
        Assert.Contains("customer_id=555", request.RequestUri!.Query);
        Assert.Equal("/subscriptions.json", request.RequestUri.AbsolutePath);
    }

    [Fact]
    public async Task ListProductsAsync_RetriesOn429ThenSucceeds()
    {
        _handler.RespondWithSequence(
            """{"errors":["Rate limited"]}""",
            """[{"product":{"id":1,"handle":"p1"}}]""",
            statusCode: HttpStatusCode.TooManyRequests);

        var products = await _gateway.ListProductsAsync();

        Assert.Single(products);
        Assert.Equal(2, _handler.Requests.Count);
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responders = new();
        private Func<HttpRequestMessage, HttpResponseMessage>? _defaultResponder;

        public List<HttpRequestMessage> Requests { get; } = new();

        public void RespondWithJson(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
        {
            _defaultResponder = _ => new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        }

        public void RespondWithSequence(params string[] jsonBodies)
        {
            _responders.Clear();
            _defaultResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(jsonBodies[^1], System.Text.Encoding.UTF8, "application/json")
            };
            foreach (var body in jsonBodies.Take(jsonBodies.Length - 1))
            {
                _responders.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
                });
            }
        }

        public void RespondWithSequence(string jsonBody, string finalJsonBody, HttpStatusCode statusCode)
        {
            _responders.Clear();
            _responders.Enqueue(_ => new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"),
                Headers = { { "Retry-After", "0" } }
            });
            _defaultResponder = _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(finalJsonBody, System.Text.Encoding.UTF8, "application/json")
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var responder = _responders.Count > 0 ? _responders.Dequeue() : _defaultResponder;
            Assert.NotNull(responder);
            return Task.FromResult(responder!(request));
        }
    }
}