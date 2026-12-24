using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioClientTests
{
    private const string ProductJson = """
        {"product":{"id":1,"handle":"pro-plan","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month","require_credit_card":false}}
        """;

    private const string SubscriptionJson = """
        {"subscription":{"id":10,"state":"active","product_price_in_cents":29900,"product":{"handle":"pro-plan","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}}
        """;

    [Fact]
    public async Task GetProductsAsync_ReadsBareArrayResponse()
    {
        var handler = new StubHandler($"[{ProductJson}]");
        var client = CreateClient(handler);

        var products = await client.GetProductsAsync("eshop-subscribe", CancellationToken.None);

        Assert.Single(products);
        Assert.Equal("pro-plan", products[0].Handle);
        Assert.Equal(29900, products[0].PriceInCents);
        Assert.Equal("https://test-site.chargify.com/product_families/handle:eshop-subscribe/products.json?per_page=200", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task GetProductsAsync_ReadsItemsEnvelopeResponse()
    {
        var handler = new StubHandler($"{{\"items\":[{ProductJson}]}}");
        var client = CreateClient(handler);

        var products = await client.GetProductsAsync("eshop-subscribe", CancellationToken.None);

        Assert.Single(products);
        Assert.Equal("pro-plan", products[0].Handle);
    }

    [Fact]
    public async Task GetCustomerSubscriptionsAsync_ReadsBothResponseShapes()
    {
        var bareArrayClient = CreateClient(new StubHandler($"[{SubscriptionJson}]"));
        var envelopeClient = CreateClient(new StubHandler($"{{\"items\":[{SubscriptionJson}]}}"));

        var fromArray = await bareArrayClient.GetCustomerSubscriptionsAsync(42, CancellationToken.None);
        var fromEnvelope = await envelopeClient.GetCustomerSubscriptionsAsync(42, CancellationToken.None);

        Assert.Single(fromArray);
        Assert.Single(fromEnvelope);
        Assert.Equal("active", fromArray[0].State);
        Assert.Equal(29900, fromEnvelope[0].ProductPriceInCents);
    }

    [Fact]
    public async Task Client_UsesBaseUrlOverrideVerbatim()
    {
        var handler = new StubHandler("{\"site\":{\"id\":1,\"currency\":\"USD\"}}");
        var client = CreateClient(handler, baseUrl: "https://billing.example.test/api");

        await client.GetSiteAsync(CancellationToken.None);

        Assert.Equal("https://billing.example.test/api/site.json", handler.LastRequest!.RequestUri!.ToString());
    }

    private static MaxioClient CreateClient(StubHandler handler, string? baseUrl = null)
    {
        var options = Options.Create(new MaxioOptions
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = baseUrl
        });

        return new MaxioClient(new HttpClient(handler), options, NullLogger<MaxioClient>.Instance);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly string _body;

        public StubHandler(string body)
        {
            _body = body;
        }

        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            });
        }
    }
}