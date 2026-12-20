using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Configuration;
using Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Subscriptions;

public class MaxioClientTests
{
    [Fact]
    public async Task ListPlansUsesHandlePrefixedFamilyPathAndReadsProducts()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains("/product_families/handle%3Atest-family/products.json", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Basic", request.Headers.Authorization?.Scheme);
            return JsonResponse(HttpStatusCode.OK,
                "[{\"product\":{\"id\":1,\"handle\":\"eshop-pro\",\"name\":\"Pro\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}]");
        });

        var client = CreateClient(handler);
        var plans = await client.ListPlansAsync(CancellationToken.None);

        Assert.Single(plans);
        Assert.Equal("eshop-pro", plans[0].Handle);
        Assert.Equal(29900, plans[0].PriceInCents);
    }

    [Fact]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var handler = new StubHandler(request =>
        {
            Assert.StartsWith("https://maxio.example.test/sandbox/product_families/",
                request.RequestUri!.AbsoluteUri, StringComparison.Ordinal);
            return JsonResponse(HttpStatusCode.OK, "[]");
        });

        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "ignored",
            ProductFamilyHandle = "test-family",
            BaseUrl = "https://maxio.example.test/sandbox/"
        };
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(settings.ApiBaseUrl) };
        var client = new MaxioClient(httpClient, Options.Create(settings), NullLogger<MaxioClient>.Instance);

        await client.ListPlansAsync(CancellationToken.None);
    }

    [Fact]
    public async Task CustomerLookupTreats404AsAbsent()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = CreateClient(handler);

        var customer = await client.FindCustomerByReferenceAsync("eshop:user-1", CancellationToken.None);

        Assert.Null(customer);
    }

    [Fact]
    public async Task DuplicateUniquenessTokenIsReportedAsDuplicateSubmission()
    {
        var handler = new StubHandler(request =>
        {
            var body = request.Content!.ReadAsStringAsync().Result;
            Assert.Contains("\"uniqueness_token\"", body);
            Assert.Contains("\"payment_collection_method\":\"remittance\"", body);
            return JsonResponse(HttpStatusCode.Conflict, "{\"errors\":[\"DuplicatePrevention::DuplicateSubmissionError\"]}");
        });

        var client = CreateClient(handler);

        await Assert.ThrowsAsync<MaxioDuplicateSubmissionException>(() =>
            client.CreateSubscriptionAsync(42, "eshop-pro", "eshop:user-1:eshop-pro", "token", CancellationToken.None));
    }

    private static MaxioClient CreateClient(StubHandler handler)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };

        var httpClient = new HttpClient(handler) { BaseAddress = new Uri(settings.ApiBaseUrl) };
        return new MaxioClient(httpClient, Options.Create(settings), NullLogger<MaxioClient>.Instance);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(_responder(request));
    }
}
