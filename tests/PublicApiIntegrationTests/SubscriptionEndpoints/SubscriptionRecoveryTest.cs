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
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionRecoveryTest
{
    [TestMethod]
    public async Task RecoversACommittedSubscriptionAfterAnUpstreamErrorAndReusesIt()
    {
        using var maxio = new MaxioHandler();
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "unused-subdomain",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://maxio.invalid/billing"
            }));
            builder.ConfigureServices(services => services.Configure<HttpClientFactoryOptions>("MaxioClient",
                options => options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = maxio)));
        });
        using var client = app.CreateClient();
        using var login = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        using var first = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        using var replay = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var recovered = await first.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(42L, recovered!.Id);
        Assert.AreEqual("active", recovered.State);
        Assert.IsNotNull(recovered.NextBillingDate);
        Assert.AreEqual(recovered, await replay.Content.ReadFromJsonAsync<SubscriptionDetails>());
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private sealed class MaxioHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionLookup;
        private int _subscriptionReads;

        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("maxio.invalid", request.RequestUri!.Host);
            var route = request.RequestUri.AbsolutePath;
            switch (route)
            {
                case "/billing/site.json":
                    return Json(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/billing/products/handle/test-plan.json":
                    return Json(HttpStatusCode.OK, new { product = Product() });
                case "/billing/customers/lookup.json" when request.RequestUri.Query == $"?reference={_customerReference}":
                    return Json(HttpStatusCode.OK, new { customer = Customer() });
                case "/billing/customers/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/billing/customers.json" when request.Method == HttpMethod.Post:
                    CustomerWrites++;
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("customer");
                    _customerReference = customer.GetProperty("reference").GetString();
                    return Json(HttpStatusCode.Created, new { customer = Customer() });
                case "/billing/subscriptions.json" when request.Method == HttpMethod.Post:
                    SubscriptionWrites++;
                    var subscription = (await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("subscription");
                    Assert.AreEqual(7, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionLookup = $"?reference={subscription.GetProperty("reference").GetString()}";
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                case "/billing/subscriptions/lookup.json" when request.RequestUri.Query == _subscriptionLookup:
                    _subscriptionReads++;
                    return Json(HttpStatusCode.OK, new
                    {
                        subscription = new
                        {
                            id = 42,
                            state = _subscriptionReads == 1 ? "pending" : "active",
                            currency = "USD",
                            product_price_in_cents = 900,
                            next_assessment_at = _subscriptionReads <= 2 ? null : "2027-01-31T00:00:00Z",
                            customer = Customer(),
                            product = Product()
                        }
                    });
                case "/billing/subscriptions/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                default:
                    throw new InvalidOperationException($"Unexpected mock Maxio route {route}");
            }
        }

        private object Customer() => new { id = 7, reference = _customerReference };

        private static object Product() => new
        {
            handle = "test-plan",
            name = "Test Plan",
            require_credit_card = false,
            product_family = new { handle = "test-family" }
        };

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
        {
            Content = JsonContent.Create(body)
        };
    }
}
