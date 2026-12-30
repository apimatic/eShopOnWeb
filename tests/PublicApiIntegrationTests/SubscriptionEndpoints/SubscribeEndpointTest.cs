using System;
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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task RetryAfterUnknownProviderOutcomeRecoversWithoutCreatingAnotherSubscription()
    {
        using var maxio = new DelayedMaxioResponse();
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "unused-site";
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ProductFamilyHandle = "test-family";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => maxio);
            }));
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var signIn = await client.PostAsJsonAsync("api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await signIn.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());

        var request = new SubscribeRequest("sample-plan");
        using var first = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);

        using var pending = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Conflict, pending.StatusCode);

        maxio.SubscriptionIsVisible = true;
        using var recovered = await client.PostAsJsonAsync("api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        var subscription = await recovered.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.AreEqual(789, subscription?.Id);
        Assert.AreEqual(1, maxio.CreateCount);
    }

    private sealed class DelayedMaxioResponse : HttpMessageHandler
    {
        private const int CustomerId = 123;
        public bool SubscriptionIsVisible { get; set; }
        public int CreateCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var reference = Uri.UnescapeDataString(request.RequestUri.Query.Replace("?reference=", ""));
            switch (request.RequestUri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Json(new { site = new { id = 456, currency = "USD", relationship_invoicing_enabled = true } });
                case "/prefix/product_families/handle:test-family/products.json":
                    return Json(new[] { new { product = new { handle = "sample-plan", name = "Sample" } } });
                case "/prefix/customers/lookup.json":
                    return Json(new { customer = new { id = CustomerId, reference } });
                case "/prefix/subscriptions/lookup.json":
                    return SubscriptionIsVisible
                        ? Json(new { subscription = new { id = 789, state = "active", currency = "USD", reference, customer = new { id = CustomerId } } })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/subscriptions.json":
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var enrollment = body.GetProperty("subscription");
                    Assert.AreEqual(CustomerId, enrollment.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("sample-plan", enrollment.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
                    CreateCount++;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                default:
                    throw new InvalidOperationException("Unexpected Maxio request.");
            }
        }

        private static HttpResponseMessage Json<T>(T body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
