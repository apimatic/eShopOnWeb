using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    public async Task AuthenticatedShopperCanBrowseAndSubscribeOnceAndOtherShoppersCannotSeeIt()
    {
        using var maxio = new FakeMaxio();
        using var factory = MakeFactory(maxio);
        using var shopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("pro"))).StatusCode);
        await SignInAsync(shopper, "demouser@microsoft.com");

        var plans = await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.IsNotNull(plans);
        CollectionAssert.AreEqual(new[] { "pro" }, plans.Plans.Select(p => p.ProductHandle).ToArray());
        Assert.AreEqual(29900L, plans.Plans[0].PriceInCents);
        Assert.AreEqual("USD", plans.Plans[0].Currency);
        Assert.AreEqual(2, maxio.PlanPages);

        var before = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, before!.Subscriptions.Count);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("foreign"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("pro"))).StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);

        // The fake simulates another request winning both writes: Maxio responds with 422 and
        // the exact reference becomes readable. Its subscription initially returns pending.
        var signup = await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("pro", "Test", "Shopper"));
        Assert.AreEqual(HttpStatusCode.OK, signup.StatusCode);
        var subscription = await signup.Content.ReadFromJsonAsync<BillingSubscriptionDto>();
        Assert.IsNotNull(subscription);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(29900L, subscription.PriceInCents);
        Assert.AreEqual(FakeMaxio.NextAssessment, subscription.NextBillingDate);

        var replay = await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("pro"));
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription, await replay.Content.ReadFromJsonAsync<BillingSubscriptionDto>());
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);

        var account = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(subscription, account!.Subscriptions.Single());
        using var otherShopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await SignInAsync(otherShopper, "admin@microsoft.com");
        var otherAccount = await otherShopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, otherAccount!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ProviderErrorsAreSanitized()
    {
        using var maxio = new FakeMaxio { Unavailable = true };
        using var factory = MakeFactory(maxio);
        using var shopper = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        await SignInAsync(shopper, "demouser@microsoft.com");
        var result = await shopper.GetAsync("api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains(FakeMaxio.ProviderDetail, StringComparison.Ordinal));
    }

    private static WebApplicationFactory<Program> MakeFactory(FakeMaxio maxio) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/provider/",
                ["Maxio:Subdomain"] = "ignored-subdomain",
                ["Maxio:ProductFamilyHandle"] = "sample-family",
                ["Maxio:ApiKey"] = maxio.ApiKey,
                ["Jwt:SigningKey"] = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")
            }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });

    private static async Task SignInAsync(HttpClient client, string userName)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new { userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", body.RootElement.GetProperty("token").GetString());
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public const string ProviderDetail = "provider detail that must not be exposed";
        public static readonly DateTimeOffset NextAssessment = new(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public string ApiKey { get; } = Guid.NewGuid().ToString("N");
        public bool Unavailable { get; init; }
        public int PlanPages { get; private set; }
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }
        private string? _customerReference;
        private string? _subscriptionReference;
        private int _subscriptionReads;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("billing.example.invalid", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x")), request.Headers.Authorization?.Parameter);
            if (Unavailable) return Reply(HttpStatusCode.TooManyRequests, new { errors = new[] { ProviderDetail } });

            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/provider/site.json":
                    return Reply(HttpStatusCode.OK, new { site = new { currency = "USD" } });
                case "/provider/products.json":
                    PlanPages++;
                    Assert.AreEqual("200", query["per_page"].ToString());
                    return query["page"].ToString() == "1"
                        ? Reply(HttpStatusCode.OK, Enumerable.Repeat(new { product = Product("foreign", "other-family") }, 199)
                            .Append(new { product = Product("card-only", "sample-family", requireCard: true) }).ToArray())
                        : Reply(HttpStatusCode.OK, new[] { new { product = Product("pro", "sample-family") } });
                case "/provider/products/handle/foreign.json":
                    return Reply(HttpStatusCode.OK, new { product = Product("foreign", "other-family") });
                case "/provider/products/handle/pro.json":
                    return Reply(HttpStatusCode.OK, new { product = Product("pro", "sample-family") });
                case "/provider/customers/lookup.json":
                    return _customerReference == query["reference"].ToString()
                        ? Reply(HttpStatusCode.OK, new { customer = Customer() }) : Reply(HttpStatusCode.NotFound);
                case "/provider/customers.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    CustomerCreates++;
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var customer = json.RootElement.GetProperty("customer");
                        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                        Assert.AreEqual("Test", customer.GetProperty("first_name").GetString());
                        _customerReference = customer.GetProperty("reference").GetString();
                    }
                    return Reply(HttpStatusCode.UnprocessableEntity);
                case "/provider/subscriptions/lookup.json":
                    return _subscriptionReference == query["reference"].ToString()
                        ? Reply(HttpStatusCode.OK, Subscription(pending: ++_subscriptionReads == 1))
                        : Reply(HttpStatusCode.NotFound);
                case "/provider/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    SubscriptionCreates++;
                    using (var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var subscription = json.RootElement.GetProperty("subscription");
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        Assert.AreEqual(42L, subscription.GetProperty("customer_id").GetInt64());
                        Assert.AreEqual("pro", subscription.GetProperty("product_handle").GetString());
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }
                    return Reply(HttpStatusCode.UnprocessableEntity);
                case "/provider/customers/42/subscriptions.json":
                    return Reply(HttpStatusCode.OK, new[] { Subscription(pending: false) });
                default:
                    throw new InvalidOperationException($"Unexpected request path: {request.RequestUri.AbsolutePath}");
            }
        }

        private object Customer() => new { id = 42, reference = _customerReference };
        private object Subscription(bool pending) => new
        {
            subscription = new
            {
                id = 81,
                reference = _subscriptionReference,
                state = pending ? "pending" : "active",
                product_price_in_cents = 29900,
                currency = "USD",
                next_assessment_at = pending ? (DateTimeOffset?)null : NextAssessment,
                customer = Customer(),
                product = Product("pro", "sample-family")
            }
        };

        private static object Product(string handle, string family, bool requireCard = false) => new
        {
            handle, name = "Plan", price_in_cents = 29900, interval = 1, interval_unit = "month",
            require_credit_card = requireCard, product_family = new { handle = family }
        };

        private static HttpResponseMessage Reply(HttpStatusCode status, object? body = null) => new(status)
        {
            Content = body is null ? null : JsonContent.Create(body)
        };
    }
}
