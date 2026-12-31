using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task ConcurrentSignupCreatesOneCustomerAndOneSubscription()
    {
        using var maxio = new MaxioStub();
        using var app = CreateApp(maxio);
        using var client = CreateClient(app);
        using var anonymous = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await AuthenticateAsync(client, "demouser@microsoft.com");

        using var catalog = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, catalog.StatusCode, await catalog.Content.ReadAsStringAsync());
        var plans = await catalog.Content.ReadFromJsonAsync<SubscriptionPlansResponse>();
        CollectionAssert.AreEqual(new[] { "example-plan" }, plans!.Plans.Select(plan => plan.Handle).ToArray());
        using var invalid = await client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("other-family-plan"));
        Assert.AreEqual(HttpStatusCode.NotFound, invalid.StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites);

        var responses = await Task.WhenAll(SignupAsync(client), SignupAsync(client));
        using var first = responses[0];
        using var second = responses[1];
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(response => response.StatusCode).ToArray());
        var created = await first.Content.ReadFromJsonAsync<SubscriptionDetails>();
        var repeated = await second.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(created, repeated);
        Assert.AreEqual(29900L, created!.PriceInCents);
        Assert.AreEqual("active", created.State);
        Assert.IsNotNull(created.NextBillingAt);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        var account = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(created, account!.Subscriptions.Single());
        await AuthenticateAsync(client, "admin@microsoft.com");
        var other = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task LostCreateResponsesAreRecoveredByReference()
    {
        using var maxio = new MaxioStub(loseCreateResponses: true);
        using var app = CreateApp(maxio);
        using var client = CreateClient(app);
        await AuthenticateAsync(client, "demouser@microsoft.com");

        using var recovered = await SignupAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode, await recovered.Content.ReadAsStringAsync());
        var account = await client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(1, account!.Subscriptions.Count);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnresolvedWriteIsNeverReplayed()
    {
        using var maxio = new MaxioStub(loseCreateResponses: true, persistSubscription: false);
        using var app = CreateApp(maxio);
        using var client = CreateClient(app);
        await AuthenticateAsync(client, "demouser@microsoft.com");

        using var first = await SignupAsync(client);
        using var repeated = await SignupAsync(client);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode, await first.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, repeated.StatusCode);
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });

    private static WebApplicationFactory<Program> CreateApp(MaxioStub maxio) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "test-placeholder",
                    ["Maxio:Subdomain"] = "unused",
                    ["Maxio:BaseUrl"] = "https://billing.example.invalid/maxio",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                }));
            builder.ConfigureTestServices(services =>
            {
                var identityDatabase = Guid.NewGuid().ToString();
                services.AddScoped(provider => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(identityDatabase)
                    .UseApplicationServiceProvider(provider)
                    .Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        });

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(token!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
    }

    private static Task<HttpResponseMessage> SignupAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new SubscribeRequest("example-plan"));

    private sealed class MaxioStub(bool loseCreateResponses = false, bool persistSubscription = true)
        : HttpMessageHandler
    {
        private static readonly object Product = new
        {
            handle = "example-plan", name = "Example plan", price_in_cents = 29900,
            interval = 1, interval_unit = "month", product_family = new { handle = "test-family" }
        };

        private readonly ConcurrentDictionary<string, int> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private int _customerWrites;
        private int _subscriptionWrites;

        public int CustomerWrites => _customerWrites;
        public int SubscriptionWrites => _subscriptionWrites;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            const string basePath = "/maxio";
            var absolutePath = Uri.UnescapeDataString(uri.AbsolutePath);
            StringAssert.StartsWith(absolutePath, basePath + "/");
            var path = absolutePath[basePath.Length..];
            QueryHelpers.ParseQuery(uri.Query).TryGetValue("reference", out var queryReference);
            var reference = queryReference.ToString();
            switch (path)
            {
                case "/site.json":
                    return Json(new { site = new { currency = "USD", test = true, relationship_invoicing_enabled = true } });
                case "/product_families/handle:test-family/products.json":
                    return Json(new[] { new { product = Product } });
                case "/customers/lookup.json":
                    return _customers.TryGetValue(reference, out var customerId)
                        ? Json(new { customer = new { id = customerId, reference } })
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/subscriptions/lookup.json":
                    return _subscriptions.TryGetValue(reference, out var subscription)
                        ? Json(subscription)
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/customers/1/subscriptions.json":
                    return Json(_subscriptions.Values.ToArray());
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            using var body = await JsonDocument.ParseAsync(await request.Content!.ReadAsStreamAsync(token),
                cancellationToken: token);
            if (path == "/customers.json")
            {
                var customer = body.RootElement.GetProperty("customer");
                reference = customer.GetProperty("reference").GetString()!;
                var id = Interlocked.Increment(ref _customerWrites);
                _customers[reference] = id;
                return WriteResponse(new { customer = new { id, reference } });
            }

            Assert.AreEqual("/subscriptions.json", path);
            var signup = body.RootElement.GetProperty("subscription");
            Assert.AreEqual("example-plan", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            reference = signup.GetProperty("reference").GetString()!;
            var enrolled = new
            {
                subscription = new
                {
                    id = Interlocked.Increment(ref _subscriptionWrites),
                    reference,
                    customer = new { id = signup.GetProperty("customer_id").GetInt32() },
                    product = Product,
                    currency = "USD",
                    state = "active",
                    next_assessment_at = "2031-01-15T12:00:00Z"
                }
            };
            if (persistSubscription)
            {
                _subscriptions[reference] = enrolled;
            }

            return WriteResponse(enrolled);
        }

        private HttpResponseMessage WriteResponse(object body) =>
            loseCreateResponses ? throw new HttpRequestException("Connection lost after sending.") : Json(body);

        private static HttpResponseMessage Json(object body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
