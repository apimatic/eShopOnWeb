using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure;

public class MaxioApiClientTests
{
    [Fact]
    public async Task UsesBaseUrlOverrideVerbatimAndBasicAuth()
    {
        var handler = new RecordingHandler(_ => JsonResponse("[{\"product\":{\"id\":1,\"handle\":\"pro\",\"name\":\"Pro\",\"price_in_cents\":100}}]"));
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "secret-key",
            Subdomain = "ignored-site",
            ProductFamilyHandle = "family",
            BaseUrl = "https://maxio.example.test/custom-base/"
        });

        var products = await client.GetProductsForFamilyAsync("family");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://maxio.example.test/custom-base/product_families/handle:family/products.json?per_page=200&page=1", request.Uri.ToString());
        Assert.Equal("Basic", request.AuthorizationScheme);
        Assert.Equal(Convert.ToBase64String(Encoding.ASCII.GetBytes("secret-key:x")), request.AuthorizationParameter);
        Assert.Single(products);
        Assert.Equal("pro", products[0].Handle);
    }

    [Fact]
    public async Task DerivesBaseUrlFromSubdomainWhenOverrideIsNotSet()
    {
        var handler = new RecordingHandler(_ => JsonResponse("[]"));
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "secret-key",
            Subdomain = "my-site",
            ProductFamilyHandle = "family"
        });

        await client.GetProductsForFamilyAsync("family");

        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://my-site.chargify.com/product_families/handle:family/products.json?per_page=200&page=1", request.Uri.ToString());
    }

    [Fact]
    public async Task CreateSubscriptionSendsExpectedPayload()
    {
        var handler = new RecordingHandler(_ => JsonResponse("{\"subscription\":{\"id\":5,\"state\":\"active\",\"reference\":\"ref\"}}", HttpStatusCode.Created));
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "secret-key",
            Subdomain = "my-site",
            ProductFamilyHandle = "family"
        });

        var subscription = await client.CreateSubscriptionAsync("eshop-pro", 42, "eshop-user:user@example.com:plan:eshop-pro");

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://my-site.chargify.com/subscriptions.json", request.Uri.ToString());
        using var document = JsonDocument.Parse(request.Body!);
        var body = document.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", body.GetProperty("product_handle").GetString());
        Assert.Equal(42, body.GetProperty("customer_id").GetInt32());
        Assert.Equal("eshop-user:user@example.com:plan:eshop-pro", body.GetProperty("reference").GetString());
        Assert.Equal("remittance", body.GetProperty("payment_collection_method").GetString());
        Assert.Equal(5, subscription.Id);
    }

    [Fact]
    public async Task LookupReturnsNullOnNotFound()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "secret-key",
            Subdomain = "my-site",
            ProductFamilyHandle = "family"
        });

        var customer = await client.GetCustomerByReferenceAsync("missing");

        Assert.Null(customer);
    }

    [Fact]
    public async Task ParsesMaxioErrorResponses()
    {
        var handler = new RecordingHandler(_ => JsonResponse("{\"errors\":[\"Reference: must be unique - that value has been taken.\"]}", HttpStatusCode.UnprocessableEntity));
        var client = CreateClient(handler, new MaxioOptions
        {
            ApiKey = "secret-key",
            Subdomain = "my-site",
            ProductFamilyHandle = "family"
        });

        var exception = await Assert.ThrowsAsync<MaxioApiException>(() =>
            client.CreateCustomerAsync("ref", "user@example.com", "User", "Customer"));

        Assert.Equal(422, exception.StatusCode);
        Assert.Contains("must be unique", exception.Errors[0]);
    }

    private static MaxioApiClient CreateClient(HttpMessageHandler handler, MaxioOptions options)
    {
        var httpClient = new HttpClient(handler);
        return new MaxioApiClient(httpClient, Options.Create(options), NullLogger<MaxioApiClient>.Instance);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<RecordedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(
                request.Method,
                request.RequestUri!,
                request.Headers.Authorization?.Scheme,
                request.Headers.Authorization?.Parameter,
                body));
            return _responder(request);
        }
    }

    private sealed record RecordedRequest(
        HttpMethod Method,
        Uri Uri,
        string? AuthorizationScheme,
        string? AuthorizationParameter,
        string? Body);
}
