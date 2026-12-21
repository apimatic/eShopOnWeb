using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionBilling;

[TestClass]
public class MaxioContractTests
{
    [TestMethod]
    public void BaseUrlUsesSpecServerTemplateAndHonoursOverride()
    {
        Assert.AreEqual("https://acme.chargify.com", new MaxioSettings { Subdomain = "acme" }.ApiBaseUrl);

        var overridden = new MaxioSettings { Subdomain = "acme", BaseUrl = "https://maxio.example.test/" };
        Assert.AreEqual("https://maxio.example.test", overridden.ApiBaseUrl);
    }

    [TestMethod]
    public void ValidatorRejectsMissingConfiguration()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings());

        Assert.IsFalse(result.Succeeded);
    }

    [TestMethod]
    public void ErrorResponseFlattensBothSpecErrorShapes()
    {
        var list = MaxioApiException.Create(
            HttpStatusCode.UnprocessableEntity,
            "subscriptions.json",
            "{\"errors\":[\"balance is due\",\"plan unavailable\"]}");
        Assert.AreEqual(2, list.Errors.Count);
        StringAssert.Contains(list.Message, "balance is due");

        var map = MaxioApiException.Create(
            HttpStatusCode.UnprocessableEntity,
            "customers.json",
            "{\"errors\":{\"customer\":\"can't be blank\"}}");
        Assert.AreEqual(1, map.Errors.Count);
        StringAssert.Contains(map.Errors[0], "customer");
    }

    [TestMethod]
    public async Task ClientUsesSpecPathBasicAuthAndSnakeCasePayload()
    {
        var handler = new RecordingHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://example.test/") };
        var client = new MaxioClient(
            http,
            Options.Create(new MaxioSettings { ApiKey = "test-api-key" }),
            NullLogger<MaxioClient>.Instance);

        var result = await client.CreateSubscriptionAsync(new MaxioCreateSubscription
        {
            CustomerId = 42,
            ProductHandle = "eshop-pro",
            Reference = "eshoponweb:subscription:test:eshop-pro"
        }, CancellationToken.None);

        Assert.AreEqual(123, result.Id);
        Assert.AreEqual(HttpMethod.Post, handler.RequestMethod);
        Assert.AreEqual("/subscriptions.json", handler.RequestPath);
        Assert.AreEqual("Basic", handler.AuthorizationScheme);
        StringAssert.Contains(handler.Body, "\"product_handle\":\"eshop-pro\"");
        StringAssert.Contains(handler.Body, "\"customer_id\":42");
        StringAssert.Contains(handler.Body, "\"reference\":");
        StringAssert.Contains(handler.Body, "\"payment_collection_method\":\"remittance\"");
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public HttpMethod? RequestMethod { get; private set; }
        public string? RequestPath { get; private set; }
        public string? AuthorizationScheme { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestMethod = request.Method;
            RequestPath = request.RequestUri?.AbsolutePath;
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    "{\"subscription\":{\"id\":123,\"state\":\"active\",\"product_price_in_cents\":29900}}",
                    Encoding.UTF8,
                    "application/json")
            };
        }
    }
}
