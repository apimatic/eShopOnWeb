using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Configuration;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class MaxioClientTests
{
    [Fact]
    public async Task GetAsync_AuthenticatesWithApiKeyAndReturnsProviderPayload()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "[{\"product\":{\"handle\":\"pro\"}}]");
        var client = CreateClient(handler, "https://sandbox-site.chargify.com/");

        var payload = await client.GetAsync("product_families/handle:plans/products.json");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.NotNull(request.Authorization);
        Assert.StartsWith("Basic ", request.Authorization);
        var credentials = Encoding.ASCII.GetString(Convert.FromBase64String(request.Authorization!["Basic ".Length..]));
        Assert.Equal("fake-api-key:X", credentials);
        Assert.Equal("pro", payload[0].GetProperty("product").GetProperty("handle").GetString());
    }

    [Fact]
    public async Task GetAsync_UsesBaseUrlOverrideExactly()
    {
        var handler = new StubHandler(HttpStatusCode.OK, "{\"product\":{}}");
        var client = CreateClient(handler, "https://proxy.example.test/custom-root/");

        await client.GetAsync("products.json");

        Assert.Equal("https://proxy.example.test/custom-root/products.json",
            Assert.Single(handler.Requests).Uri);
    }

    [Fact]
    public async Task PostAsync_SendsJsonPayload()
    {
        var handler = new StubHandler(HttpStatusCode.Created, "{\"subscription\":{\"id\":42}}");
        var client = CreateClient(handler, "https://sandbox-site.chargify.com/");

        var result = await client.PostAsync("subscriptions.json", new { customer_id = 7 });

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("application/json", request.ContentType);
        Assert.Contains("\"customer_id\":7", request.Body);
        Assert.Equal(42, result.GetProperty("subscription").GetProperty("id").GetInt32());
    }

    [Fact]
    public async Task GetAsync_TranslatesProviderErrors()
    {
        var handler = new StubHandler(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Email is invalid\"]}");
        var client = CreateClient(handler, "https://sandbox-site.chargify.com/");

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() => client.GetAsync("customers.json"));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("Email is invalid", exception.Errors);
    }

    [Fact]
    public async Task GetAsync_RetriesTransientFailuresButPostDoesNot()
    {
        var handler = new StubHandler(HttpStatusCode.ServiceUnavailable, "{}");
        var client = CreateClient(handler, "https://sandbox-site.chargify.com/");

        await Assert.ThrowsAsync<MaxioApiException>(() => client.GetAsync("products.json"));
        Assert.Equal(3, handler.Requests.Count);

        handler.Requests.Clear();
        await Assert.ThrowsAsync<MaxioApiException>(() => client.PostAsync("subscriptions.json", new { }));
        Assert.Single(handler.Requests);
    }

    private static MaxioClient CreateClient(StubHandler handler, string baseUrl) =>
        new(new HttpClient(handler),
            Options.Create(new MaxioSettings
            {
                ApiKey = "fake-api-key",
                Subdomain = "sandbox-site",
                BaseUrl = baseUrl
            }),
            NullLogger<MaxioClient>.Instance);

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string? Authorization, string? ContentType, string Body);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _body;

        public StubHandler(HttpStatusCode statusCode, string body)
        {
            _statusCode = statusCode;
            _body = body;
        }

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!.ToString(),
                request.Headers.Authorization?.ToString(),
                request.Content?.Headers.ContentType?.MediaType,
                content));
            return new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_body, Encoding.UTF8, "application/json")
            };
        }
    }
}
