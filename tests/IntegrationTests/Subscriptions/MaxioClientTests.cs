#nullable enable

using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Subscriptions;

public class MaxioClientTests
{
    [Fact]
    public async Task ListProductsForFamilyUsesHandleAndParsesCatalog()
    {
        var handler = new StubHttpMessageHandler(_ => JsonResponse(
            "[{\"product\":{\"id\":7130995,\"name\":\"Pro Plan\",\"handle\":\"eshop-pro\","
            + "\"description\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\","
            + "\"require_credit_card\":false,\"taxable\":false,\"product_family\":{\"id\":1,"
            + "\"name\":\"eShopSubscribe\",\"handle\":\"eshop-subscribe\"}}}]"));
        var httpClient = new HttpClient(handler);
        var client = NewClient(httpClient, new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "cp-exp-2",
            ProductFamilyHandle = "eshop-subscribe"
        });

        var products = await client.ListProductsForFamilyAsync("eshop-subscribe");

        var product = Assert.Single(products);
        Assert.Equal("eshop-pro", product.Handle);
        Assert.Equal(29900, product.PriceInCents);
        Assert.Equal("eshop-subscribe", product.ProductFamily!.Handle);
        Assert.Equal("/product_families/handle:eshop-subscribe/products.json", handler.LastRequest!.RequestUri!.AbsolutePath);
        Assert.Contains("per_page=200", handler.LastRequest.RequestUri.Query);
        Assert.Contains("include_archived=false", handler.LastRequest.RequestUri.Query);
        Assert.Equal("Basic", httpClient.DefaultRequestHeaders.Authorization!.Scheme);
        Assert.Equal(
            Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")),
            httpClient.DefaultRequestHeaders.Authorization.Parameter);
    }

    [Fact]
    public async Task CreateSubscriptionPostsSnakeCasePayload()
    {
        var handler = new StubHttpMessageHandler(_ => JsonResponse(
            "{\"subscription\":{\"id\":99,\"state\":\"active\",\"reference\":\"ref-1\","
            + "\"product_price_in_cents\":29900,\"currency\":\"USD\",\"current_period_ends_at\":"
            + "\"2027-01-24T17:10:23+05:00\",\"customer\":{\"id\":42,\"first_name\":\"Demo\","
            + "\"last_name\":\"User\",\"email\":\"demo@example.com\"},\"product\":{\"id\":1,"
            + "\"name\":\"Pro Plan\",\"handle\":\"eshop-pro\",\"price_in_cents\":29900,"
            + "\"interval\":1,\"interval_unit\":\"month\"}}}",
            HttpStatusCode.Created));
        var client = NewClient(new HttpClient(handler), new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "cp-exp-2",
            ProductFamilyHandle = "eshop-subscribe"
        });

        var subscription = await client.CreateSubscriptionAsync(new MaxioNewSubscription
        {
            CustomerId = 42,
            ProductHandle = "eshop-pro",
            Reference = "ref-1",
            PaymentCollectionMethod = "remittance"
        });

        Assert.Equal(99, subscription.Id);
        Assert.Equal("active", subscription.State);
        Assert.Equal("eshop-pro", subscription.Product!.Handle);
        Assert.Equal(29900, subscription.ProductPriceInCents);
        Assert.NotNull(handler.LastRequestBody);
        Assert.Contains("\"customer_id\":42", handler.LastRequestBody);
        Assert.Contains("\"product_handle\":\"eshop-pro\"", handler.LastRequestBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", handler.LastRequestBody);
        Assert.DoesNotContain("CustomerId", handler.LastRequestBody);
    }

    [Fact]
    public async Task FindCustomerByReferenceReturnsNullOn404()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = NewClient(new HttpClient(handler), new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "cp-exp-2",
            ProductFamilyHandle = "eshop-subscribe"
        });

        var customer = await client.FindCustomerByReferenceAsync("missing");

        Assert.Null(customer);
        Assert.Contains("reference=missing", handler.LastRequest!.RequestUri!.Query);
    }

    [Fact]
    public void BaseUrlOverrideIsUsedVerbatim()
    {
        var httpClient = new HttpClient(new StubHttpMessageHandler(_ => JsonResponse("[]")));
        NewClient(httpClient, new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "ignored",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = "https://billing.example.test/custom-root"
        });

        Assert.Equal(new Uri("https://billing.example.test/custom-root/"), httpClient.BaseAddress);
    }

    [Fact]
    public async Task ErrorResponseIsFlattenedFromSpecShapes()
    {
        var handler = new StubHttpMessageHandler(_ => JsonResponse(
            "{\"errors\":[\"No payment method was on file for the $299.00 balance\"]}",
            HttpStatusCode.UnprocessableEntity));
        var client = NewClient(new HttpClient(handler), new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "cp-exp-2",
            ProductFamilyHandle = "eshop-subscribe"
        });

        var exception = await Assert.ThrowsAsync<MaxioApiException>(
            () => client.CreateSubscriptionAsync(new MaxioNewSubscription()));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, exception.StatusCode);
        Assert.Contains("No payment method was on file", Assert.Single(exception.Errors));
    }

    private static MaxioClient NewClient(HttpClient httpClient, MaxioOptions options)
    {
        return new MaxioClient(
            httpClient,
            Options.Create(options),
            Substitute.For<ILogger<MaxioClient>>());
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return _responder(request);
        }
    }
}
