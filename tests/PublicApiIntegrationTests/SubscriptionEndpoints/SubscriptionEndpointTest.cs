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
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTest
{
    [TestMethod]
    public async Task SignupRecoversFromMaxioDuplicateConflictsAndOnlyListsTheOwnersSubscription()
    {
        using var maxio = new ConcurrentSignupHandler();
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:Subdomain"] = "unused-test-subdomain",
                    ["Maxio:ProductFamilyHandle"] = "example-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/prefix/"
                }));
            builder.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using var anonymous = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "example-plan" });
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        using var signup = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "example-plan", customerId = 1000 });
        Assert.AreEqual(HttpStatusCode.OK, signup.StatusCode);
        var subscription = await signup.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.IsNotNull(subscription);
        Assert.AreEqual("example-plan", subscription.PlanHandle);
        Assert.AreEqual(1200L, subscription.PriceInCents);
        Assert.AreEqual("USD", subscription.Currency);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), subscription.NextBillingAt);

        using var retry = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "example-plan" });
        Assert.AreEqual(HttpStatusCode.OK, retry.StatusCode);
        Assert.AreEqual(subscription, await retry.Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);

        var mine = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.IsNotNull(mine);
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(subscription, mine.Subscriptions[0]);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        var otherAccount = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.IsNotNull(otherAccount);
        Assert.AreEqual(0, otherAccount.Subscriptions.Count);
    }

    private sealed class ConcurrentSignupHandler : HttpMessageHandler
    {
        private const long CustomerId = 50;
        private string? _customerReference;
        private string? _subscriptionReference;
        private int _subscriptionLookupsAfterCreation;
        private readonly object _product = new
        {
            handle = "example-plan",
            name = "Example plan",
            require_credit_card = false,
            product_family = new { handle = "example-family" }
        };

        public int CustomerPosts { get; private set; }
        public int SubscriptionPosts { get; private set; }

        private object Customer => new { id = CustomerId, reference = _customerReference };
        private object Subscription(bool pending = false) => new
        {
            id = 100,
            reference = _subscriptionReference,
            customer = Customer,
            product = _product,
            product_price_in_cents = 1200,
            currency = "USD",
            state = pending ? "pending" : "active",
            current_period_ends_at = pending ? null : "2030-01-01T00:00:00Z",
            payment_collection_method = "remittance"
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            switch (uri.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Json(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/prefix/products/handle/example-plan.json":
                    return Json(new { product = _product });
                case "/prefix/customers/lookup.json":
                    return _customerReference is not null && uri.Query == $"?reference={_customerReference}"
                        ? Json(new { customer = Customer })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/subscriptions/lookup.json":
                    return _subscriptionReference is not null && uri.Query == $"?reference={_subscriptionReference}"
                        ? Json(new { subscription = Subscription(pending: _subscriptionLookupsAfterCreation++ == 0) })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/customers.json" when request.Method == HttpMethod.Post:
                {
                    CustomerPosts++;
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    _customerReference = body.GetProperty("customer").GetProperty("reference").GetString();
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                }
                case "/prefix/subscriptions.json" when request.Method == HttpMethod.Post:
                {
                    SubscriptionPosts++;
                    var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var subscription = body.GetProperty("subscription");
                    Assert.AreEqual(CustomerId, subscription.GetProperty("customer_id").GetInt64());
                    Assert.AreEqual("example-plan", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);
                }
                case "/prefix/customers/50/subscriptions.json":
                    return Json(new[] { new { subscription = Subscription() } });
                default:
                    Assert.Fail($"Unexpected Maxio request {request.Method} {uri.AbsolutePath}");
                    return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
