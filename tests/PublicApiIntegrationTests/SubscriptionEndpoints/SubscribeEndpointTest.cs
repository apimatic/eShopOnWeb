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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task DuplicateSignupWaitsForTheExistingSubscriptionToFinish()
    {
        using var handler = new ConflictingSignup();
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/gateway"
                }));
            builder.ConfigureServices(services =>
                services.ConfigureAll<HttpClientFactoryOptions>(options =>
                    options.HttpMessageHandlerBuilderActions.Add(http => http.PrimaryHandler = handler)));
        });
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using var login = await client.PostAsJsonAsync("api/authenticate",
            new { Username = "demouser@microsoft.com", Password = AuthorizationConstants.DEFAULT_PASSWORD });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        using var response = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var confirmation = await response.Content.ReadFromJsonAsync<SubscribeResponse>();
        Assert.AreEqual(17L, confirmation?.Subscription.Id);
        Assert.AreEqual("active", confirmation?.Subscription.State);
        Assert.IsNotNull(confirmation?.Subscription.NextBillingAt);
        Assert.AreEqual(4, handler.SubscriptionLookups);
    }

    private sealed class ConflictingSignup : HttpMessageHandler
    {
        public int SubscriptionLookups { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.test", request.RequestUri?.Host);
            switch (request.RequestUri?.AbsolutePath)
            {
                case "/gateway/customers/lookup.json":
                    return Reply(new { customer = new { id = 5 } });
                case "/gateway/product_families/handle:test-family/products.json":
                    return Reply(new[] { new { product = new { handle = "test-plan" } } });
                case "/gateway/site.json":
                    return Reply(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/gateway/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    using (var content = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var subscription = content.RootElement.GetProperty("subscription");
                        Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual(5L, subscription.GetProperty("customer_id").GetInt64());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        Assert.AreEqual(subscription.GetProperty("reference").GetString(),
                            content.RootElement.GetProperty("uniqueness_token").GetString());
                    }
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                case "/gateway/subscriptions/lookup.json":
                    SubscriptionLookups++;
                    return SubscriptionLookups switch
                    {
                        1 => new HttpResponseMessage(HttpStatusCode.NotFound),
                        2 => Subscription("pending", null),
                        3 => Subscription("active", null),
                        _ => Subscription("active", "2030-02-01T00:00:00Z")
                    };
                default:
                    Assert.Fail("Unexpected billing API route.");
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        }

        private static HttpResponseMessage Subscription(string state, string? nextBillingAt) => Reply(new
        {
            subscription = new
            {
                id = 17, state, currency = "USD", next_assessment_at = nextBillingAt, customer = new { id = 5 }
            }
        });

        private static HttpResponseMessage Reply(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
