using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class MaxioClientTests
{
    [Fact]
    public async Task PostAsync_PutsUniquenessTokenAlongsideResource()
    {
        var handler = new CapturingHandler();
        var client = CreateClient(handler);

        var result = await client.PostAsync<Dictionary<string, JsonElement>>(
            "subscriptions.json",
            new
            {
                subscription = new
                {
                    customer_id = 42,
                    product_handle = "eshop-pro",
                    reference = "eshop:user@example.com:subscription:eshop-pro"
                }
            },
            "uniqueness-token-123",
            CancellationToken.None);

        Assert.NotNull(result);
        using var body = JsonDocument.Parse(handler.Body!);
        Assert.Equal(42, body.RootElement.GetProperty("subscription").GetProperty("customer_id").GetInt32());
        Assert.Equal("uniqueness-token-123", body.RootElement.GetProperty("uniqueness_token").GetString());
        Assert.StartsWith("Basic ", handler.Authorization);
    }

    [Fact]
    public async Task GetAsync_ReturnsNullForNotFound()
    {
        var handler = new CapturingHandler { StatusCode = HttpStatusCode.NotFound };
        var client = CreateClient(handler);

        var result = await client.GetAsync<Dictionary<string, JsonElement>>(
            "customers/lookup.json?reference=missing", CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public void BuildBaseAddress_UsesConfiguredOverrideVerbatim()
    {
        var settings = new MaxioSettings
        {
            Subdomain = "ignored-when-override-is-set",
            BaseUrl = "https://gateway.example.test/api/v1/billing/"
        };

        Assert.Equal(settings.BaseUrl, MaxioClient.BuildBaseAddress(settings).AbsoluteUri);
    }

    [Fact]
    public void BuildBaseAddress_DerivesSiteUrlFromSubdomain()
    {
        var settings = new MaxioSettings { Subdomain = "sandbox-site", ProductFamilyHandle = "family" };

        Assert.Equal("https://sandbox-site.chargify.com/", MaxioClient.BuildBaseAddress(settings).AbsoluteUri);
    }

    private static MaxioClient CreateClient(HttpMessageHandler handler)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-api-key",
            Subdomain = "sandbox-site",
            ProductFamilyHandle = "family"
        };
        var options = Options.Create(settings);
        var httpClient = new HttpClient(handler) { BaseAddress = MaxioClient.BuildBaseAddress(settings) };
        return new MaxioClient(httpClient, options, NullLogger<MaxioClient>.Instance);
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string? Body { get; private set; }
        public string? Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Authorization = request.Headers.Authorization?.ToString();
            var content = StatusCode == HttpStatusCode.OK
                ? "{\"subscription\":{\"id\":1}}"
                : "{\"errors\":[\"not found\"]}";
            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(content, Encoding.UTF8, "application/json")
            };
        }
    }
}
