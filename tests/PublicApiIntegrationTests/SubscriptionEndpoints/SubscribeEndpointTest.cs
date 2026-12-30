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
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task A_lost_signup_response_is_reconciled_by_reference_without_a_second_create()
    {
        using var maxio = new MaxioHandler();
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.ProductFamilyHandle = "test-family";
                    options.BaseUrl = "https://billing.example.invalid/prefix";
                });
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => maxio);
            }));

        using var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        var signIn = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var authentication = await signIn.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token);

        var request = new SubscribeRequest("test-plan");
        var first = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, first.StatusCode);

        var pending = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.Conflict, pending.StatusCode);

        maxio.ShowSubscription = true;
        var replay = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await replay.Content.ReadFromJsonAsync<SubscriptionSummary>();
        Assert.AreEqual(123L, subscription!.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(2900L, subscription.PriceInCents);
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
    }

    private sealed class MaxioHandler : HttpMessageHandler
    {
        private const long CustomerId = 42;
        private string? _customerReference;
        private string? _subscriptionReference;

        public bool ShowSubscription { get; set; }
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/prefix/product_families/handle:test-family/products.json":
                    return Json(HttpStatusCode.OK, new[] { new { product = new { handle = "test-plan", name = "Test plan" } } });
                case "/prefix/site.json":
                    return Json(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/prefix/customers/lookup.json":
                    return _customerReference == null ? new HttpResponseMessage(HttpStatusCode.NotFound) :
                        Json(HttpStatusCode.OK, new { customer = new { id = CustomerId, reference = _customerReference } });
                case "/prefix/customers.json":
                    CustomerCreates++;
                    var createCustomer = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    _customerReference = createCustomer.GetProperty("customer").GetProperty("reference").GetString();
                    return Json(HttpStatusCode.Created, new { customer = new { id = CustomerId, reference = _customerReference } });
                case "/prefix/subscriptions.json":
                    SubscriptionCreates++;
                    var createSubscription = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var signup = createSubscription.GetProperty("subscription");
                    Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual(CustomerId, signup.GetProperty("customer_id").GetInt64());
                    _subscriptionReference = signup.GetProperty("reference").GetString();
                    throw new HttpRequestException("Connection interrupted after Maxio processed the enrollment.");
                case "/prefix/subscriptions/lookup.json" when ShowSubscription:
                    Assert.AreEqual($"?reference={_subscriptionReference}", request.RequestUri.Query);
                    return Json(HttpStatusCode.OK, new
                    {
                        subscription = new
                        {
                            id = 123,
                            state = "active",
                            currency = "USD",
                            product_price_in_cents = 2900,
                            next_assessment_at = "2027-02-01T00:00:00Z",
                            reference = _subscriptionReference,
                            customer = new { id = CustomerId, reference = _customerReference },
                            product = new { handle = "test-plan", name = "Test plan" }
                        }
                    });
                case "/prefix/subscriptions/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                default:
                    Assert.Fail($"Unexpected Maxio request {request.Method} {request.RequestUri.AbsolutePath}");
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status) { Content = JsonContent.Create(body) };
    }
}
