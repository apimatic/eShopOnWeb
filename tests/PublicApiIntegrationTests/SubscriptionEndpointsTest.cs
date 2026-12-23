using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task ConcurrentEnrollmentAlreadyInMaxioReturnsSettledSubscription()
    {
        var maxio = new EnrollmentAlreadyInProgress();
        using var root = new WebApplicationFactory<Program>();
        using var app = root.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/override",
                ["Maxio:ProductFamilyHandle"] = "sample-family",
                ["Maxio:ApiKey"] = "fixture-key"
            }));
            builder.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using var anonymous = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        using var legacy = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.Unauthorized, legacy.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;

        using var login = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        using var response = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest { PlanHandle = "sample-plan" });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var receipt = await response.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.IsNotNull(receipt);
        Assert.AreEqual(456L, receipt.Id);
        Assert.AreEqual("active", receipt.State);
        Assert.AreEqual(1100L, receipt.PriceInCents);
        Assert.IsNotNull(receipt.NextBillingAt);

        using var replay = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest { PlanHandle = "sample-plan" });
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(receipt, await replay.Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    private sealed class EnrollmentAlreadyInProgress : HttpMessageHandler
    {
        private int _subscriptionLookups;
        internal int SubscriptionPosts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var reference = Uri.UnescapeDataString(uri.Query.Replace("?reference=", "", StringComparison.Ordinal));
            switch (uri.AbsolutePath)
            {
                case "/override/customers/lookup.json":
                    return Json(new { customer = new { id = 123, reference } });
                case "/override/product_families/handle:sample-family.json":
                    return Json(new { product_family = new { handle = "sample-family" } });
                case "/override/product_families/handle:sample-family/products.json":
                    return Json(new[] { new { product = new
                    {
                        handle = "sample-plan", name = "Sample Plan", price_in_cents = 1100,
                        interval = 1, interval_unit = "month", require_credit_card = false
                    } } });
                case "/override/site.json":
                    return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/override/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    SubscriptionPosts++;
                    var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(123, body.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("sample-plan", body.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    return Json(new { errors = new[] { "Reference: must be unique." } }, HttpStatusCode.UnprocessableEntity);
                case "/override/subscriptions/lookup.json":
                    _subscriptionLookups++;
                    if (_subscriptionLookups == 1)
                    {
                        return new HttpResponseMessage(HttpStatusCode.NotFound);
                    }
                    var pending = _subscriptionLookups == 2;
                    return Json(new { subscription = new
                    {
                        id = 456, reference, customer = new { id = 123 }, currency = "USD",
                        product = new { handle = "sample-plan", name = "Sample Plan" }, product_price_in_cents = 1100,
                        state = pending ? "pending" : "active", next_assessment_at = pending ? null : "2027-01-24T10:00:00Z"
                    } });
                default:
                    throw new InvalidOperationException($"Unexpected Maxio request: {request.Method} {uri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Json<T>(T body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
