using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionEndpointTests
{
    [TestMethod]
    public async Task ParallelSignupIsIdempotentAndScopedToTheCaller()
    {
        using var app = new BillingApplication();
        using var shopper = app.NewClient();
        using var otherUser = app.NewClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest())).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/my-subscriptions")).StatusCode);
        await AuthenticateAsync(shopper, "demouser@microsoft.com");
        await AuthenticateAsync(otherUser, "admin@microsoft.com");

        var plans = (await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans"))!.Plans;
        Assert.AreEqual("monthly", plans.Single().Handle, "Only the eligible family plan from page two should be listed.");
        Assert.AreEqual(4200L, plans.Single().PriceInCents);
        Assert.AreEqual("USD", plans.Single().Currency);
        Assert.AreEqual(0, (await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions.Count);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest())).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(shopper, "foreign")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(shopper, "card-required")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await SubscribeAsync(shopper, "archived")).StatusCode);
        Assert.AreEqual(0, app.Maxio.CustomerCount);

        var responses = await Task.WhenAll(SubscribeAsync(shopper, "monthly"), SubscribeAsync(shopper, "monthly"));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var first = (await responses[0].Content.ReadFromJsonAsync<SubscriptionDto>())!;
        Assert.AreEqual(first, await responses[1].Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual("active", first.State);
        Assert.AreEqual(4200L, first.PriceInCents);
        Assert.IsNotNull(first.NextBillingDate);
        Assert.AreEqual(1, app.Maxio.CustomerCount);
        Assert.AreEqual(1, app.Maxio.SubscriptionCount);

        Assert.AreEqual(first, (await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions.Single());
        Assert.AreEqual(0, (await otherUser.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CommittedWriteWithLostResponseIsReconciledWithoutReposting()
    {
        using var app = new BillingApplication();
        app.Maxio.LoseCreateResponse = true;
        using var shopper = app.NewClient();
        await AuthenticateAsync(shopper, "demouser@microsoft.com");

        var response = await SubscribeAsync(shopper, "monthly");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, app.Maxio.SubscriptionPosts);
        Assert.AreEqual(1, app.Maxio.SubscriptionCount);
        Assert.AreEqual((await response.Content.ReadFromJsonAsync<SubscriptionDto>())!.Id,
            (await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions.Single().Id);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient http, string planHandle) =>
        // An extraneous caller-supplied identity must not affect ownership.
        http.PostAsJsonAsync("api/subscriptions", new { planHandle, userId = "someone-else" });

    private static async Task AuthenticateAsync(HttpClient http, string userName)
    {
        using var response = await http.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = userName, Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var auth = (await response.Content.ReadFromJsonAsync<AuthenticateResponse>())!;
        Assert.IsTrue(auth.Result);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private sealed class BillingApplication : WebApplicationFactory<Program>
    {
        public FakeMaxio Maxio { get; } = new();
        public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["SeedDemoUsers"] = "true",
                ["Jwt:SigningKey"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["Maxio:ApiKey"] = "test-placeholder",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ProductFamilyHandle"] = "selected-family",
                ["Maxio:BaseUrl"] = "https://billing.invalid/custom-prefix"
            }));
            builder.ConfigureServices(services => services.PostConfigure<HttpClientFactoryOptions>("MaxioClient", options =>
                options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = Maxio)));
            return base.CreateHost(builder);
        }
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        private readonly Dictionary<string, Customer> _customers = new();
        private readonly Dictionary<string, object> _subscriptions = new();
        public int CustomerCount => _customers.Count;
        public int SubscriptionCount => _subscriptions.Count;
        public int SubscriptionPosts { get; private set; }
        public bool LoseCreateResponse { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("billing.invalid", request.RequestUri!.Host);
            Assert.IsTrue(request.RequestUri.AbsolutePath.StartsWith("/custom-prefix/", StringComparison.Ordinal));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = request.RequestUri.AbsolutePath["/custom-prefix/".Length..];
            var query = request.RequestUri.Query;
            if (path == "site.json")
                return Reply(new { site = new { currency = "USD", test = true, relationship_invoicing_enabled = true } });
            if (path == "products.json")
                return query.StartsWith("?page=1&", StringComparison.Ordinal)
                    ? Reply(Enumerable.Repeat(new { product = Product("foreign") }, 200).ToArray())
                    : Reply(new[] { new { product = Product("monthly") }, new { product = Product("card-required") }, new { product = Product("archived") } });
            if (path.StartsWith("products/handle/", StringComparison.Ordinal))
                return Reply(new { product = Product(path["products/handle/".Length..^5]) });

            using var body = request.Content == null ? null : JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
            // Give concurrent client requests time to independently attempt a write.
            if (body != null)
                await Task.Delay(30, ct);
            lock (_customers)
            {
                if (path == "customers/lookup.json")
                    return _customers.TryGetValue(query["?reference=".Length..], out var customer)
                        ? Reply(new { customer }) : Reply(HttpStatusCode.NotFound);
                if (path == "customers.json" && body != null)
                {
                    var payload = body.RootElement.GetProperty("customer");
                    var reference = payload.GetProperty("reference").GetString()!;
                    var created = new Customer(_customers.Count + 1, reference);
                    return _customers.TryAdd(reference, created)
                        ? Reply(new { customer = created }, HttpStatusCode.Created) : Reply(HttpStatusCode.UnprocessableEntity);
                }
                if (path == "subscriptions/lookup.json")
                    return _subscriptions.TryGetValue(query["?reference=".Length..], out var subscription)
                        ? Reply(subscription) : Reply(HttpStatusCode.NotFound);
                if (path == "subscriptions.json" && body != null)
                {
                    SubscriptionPosts++;
                    var payload = body.RootElement.GetProperty("subscription");
                    Assert.AreEqual("remittance", payload.GetProperty("payment_collection_method").GetString());
                    var reference = payload.GetProperty("reference").GetString()!;
                    var customerId = payload.GetProperty("customer_id").GetInt32();
                    var item = new { subscription = new
                    {
                        id = 71, reference, state = "active", currency = "USD", product_price_in_cents = 4200,
                        next_assessment_at = "2027-01-31T12:00:00Z", product = Product(payload.GetProperty("product_handle").GetString()!),
                        customer = _customers.Values.Single(c => c.id == customerId)
                    } };
                    return !_subscriptions.TryAdd(reference, item) ? Reply(HttpStatusCode.UnprocessableEntity)
                        : LoseCreateResponse ? Reply(HttpStatusCode.ServiceUnavailable) : Reply(item, HttpStatusCode.Created);
                }
                if (path == "customers/1/subscriptions.json")
                    return Reply(_subscriptions.Values.ToArray());
                Assert.Fail($"Unexpected Maxio request: {request.Method} {path}");
                return Reply(HttpStatusCode.NotFound);
            }
        }

        private static object Product(string handle) => new
        {
            id = 41, handle, name = "Monthly plan", price_in_cents = 4200, interval = 1, interval_unit = "month",
            archived_at = handle == "archived" ? "2026-01-31T12:00:00Z" : null,
            require_credit_card = handle == "card-required", product_family = new { handle = handle == "foreign" ? "other-family" : "selected-family" }
        };

        private static HttpResponseMessage Reply(HttpStatusCode status) => new(status);
        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        private sealed record Customer(int id, string reference);
    }
}
