using System.Net;
using System.Text;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioApiClientTests
{
    [Fact]
    public async Task GetProductsAsync_UsesBaseUrlOverrideAndBasicAuth()
    {
        HttpRequestMessage? capturedRequest = null;
        var handler = new StubHttpMessageHandler(request =>
        {
            capturedRequest = request;
            const string json = """
                [{"product":{"id":2,"name":"Pro Plan","handle":"test-pro","description":null,"price_in_cents":29900,"interval":1,"interval_unit":"month","product_price_point_id":10,"product_price_point_handle":"pp","default_product_price_point_id":10,"require_credit_card":false,"request_credit_card":true,"taxable":false,"archived_at":null}}]
                """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        });

        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-api-key",
            BaseUrl = "https://override.example.test/custom-prefix/",
            ProductFamilyHandle = "test-family"
        });

        using var httpClient = new HttpClient(handler);
        var client = new MaxioApiClient(httpClient, options, NullLogger<MaxioApiClient>.Instance);

        var products = await client.GetProductsAsync(123);

        var product = Assert.Single(products);
        Assert.Equal("test-pro", product.Handle);
        Assert.Equal(29900, product.PriceInCents);
        Assert.NotNull(capturedRequest);
        Assert.Equal(
            "https://override.example.test/custom-prefix/product_families/123/products.json?page=1&per_page=200",
            capturedRequest!.RequestUri!.ToString());
        Assert.Equal("Basic", capturedRequest.Headers.Authorization!.Scheme);
        var expectedCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-api-key:x"));
        Assert.Equal(expectedCredentials, capturedRequest.Headers.Authorization.Parameter);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }
}
