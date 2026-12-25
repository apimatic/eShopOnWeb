using System;
using System.Collections.Generic;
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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    private static readonly SubscribeRequest Signup = new() { ProductHandle = "example-pro", FirstName = "Test", LastName = "Shopper" };

    [TestMethod]
    public async Task RequiresBearerAuthenticationOnAllRoutes()
    {
        using var app = CreateApp(new MaxioStub());
        using var client = app.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
    }

    [TestMethod]
    public async Task ListsEnrollablePlansAndIsolatesCustomers()
    {
        using var stub = new MaxioStub();
        using var app = CreateApp(stub);
        using var client = await SignInAsync(app);
        using var other = await SignInAsync(app, "admin@microsoft.com");
        var plans = await client.GetFromJsonAsync<SubscriptionPlan[]>("/api/subscription-plans");
        Assert.AreEqual(1, plans!.Length);
        Assert.AreEqual("example-pro", plans[0].ProductHandle);
        Assert.AreEqual(12500L, plans[0].PriceInCents);
        Assert.AreEqual("EUR", plans[0].Currency);
        CollectionAssert.AreEqual(Array.Empty<SubscriptionDetails>(), await client.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "example-pro" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/subscriptions",
            new { productHandle = "archived", firstName = "Test", lastName = "Shopper" })).StatusCode);
        Assert.AreEqual(0, stub.CustomerWrites);
        var created = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var details = (await created.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
        Assert.AreEqual("active", details.State);
        Assert.AreEqual(12000L, details.PriceInCents); // Subscribed price, not today's catalog price.
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T12:00:00Z"), details.NextBillingDate);
        CollectionAssert.AreEqual(new[] { details }, await client.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions"));
        CollectionAssert.AreEqual(Array.Empty<SubscriptionDetails>(), await other.GetFromJsonAsync<SubscriptionDetails[]>("/api/my-subscriptions"));
    }

    [TestMethod]
    public async Task ConcurrentClickAndReplaySendOnlyOneSubscriptionPost()
    {
        using var stub = new MaxioStub { BlockCreate = true };
        using var app = CreateApp(stub);
        using var client = await SignInAsync(app);
        var first = client.PostAsJsonAsync("/api/subscriptions", Signup);
        try
        {
            await stub.StartedCreate.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var overlapping = await client.PostAsJsonAsync("/api/subscriptions", Signup);
            Assert.AreEqual(HttpStatusCode.Conflict, overlapping.StatusCode);
        }
        finally
        {
            stub.FinishCreate.TrySetResult();
        }
        var created = await first;
        var replay = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(await created.Content.ReadFromJsonAsync<SubscriptionDetails>(), await replay.Content.ReadFromJsonAsync<SubscriptionDetails>());
        Assert.AreEqual(1, stub.CustomerWrites);
        Assert.AreEqual(1, stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AmbiguousFailureNeverRepostsAndCanReconcileLater()
    {
        using var stub = new MaxioStub { HideSubscription = true };
        using var app = CreateApp(stub);
        using var client = await SignInAsync(app);
        var uncertain = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, uncertain.StatusCode);
        Assert.IsFalse((await uncertain.Content.ReadAsStringAsync()).Contains("provider-private"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        stub.HideSubscription = false;
        Assert.AreEqual(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        Assert.AreEqual(1, stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConfirmedValidationFailureCanBeRetriedWithoutRecreatingCustomer()
    {
        using var stub = new MaxioStub { RejectCreate = true };
        using var app = CreateApp(stub);
        using var client = await SignInAsync(app);
        var rejected = await client.PostAsJsonAsync("/api/subscriptions", Signup);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("provider-private"));
        stub.RejectCreate = false;
        Assert.AreEqual(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/subscriptions", Signup)).StatusCode);
        Assert.AreEqual(1, stub.CustomerWrites);
        Assert.AreEqual(2, stub.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateApp(MaxioStub stub) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Development")
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "stub-key",
                ["Maxio:Subdomain"] = "ignored-by-base-url",
                ["Maxio:BaseUrl"] = "https://billing.example.test/prefix",
                ["Maxio:ProductFamilyHandle"] = "example-family"
            }))
            .ConfigureTestServices(services => services.AddHttpClient("Maxio").ConfigurePrimaryHttpMessageHandler(() => stub)));

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> app, string username = "demouser@microsoft.com")
    {
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var result = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        result.EnsureSuccessStatusCode();
        var auth = await result.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
        return client;
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private const string Product = """
            {"handle":"example-pro","name":"Pro","price_in_cents":12500,"interval":1,"interval_unit":"month","require_credit_card":false,"archived_at":null}
            """;
        private string? _customerReference;
        private string? _subscriptionReference;
        public bool BlockCreate { get; init; }
        public bool HideSubscription { get; set; }
        public bool RejectCreate { get; set; }
        public int CustomerWrites;
        public int SubscriptionWrites;
        public TaskCompletionSource StartedCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.test", request.RequestUri!.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
            Assert.AreEqual("c3R1Yi1rZXk6eA==", request.Headers.Authorization.Parameter); // stub-key:x
            var query = request.RequestUri.Query;
            switch (request.Method.Method, request.RequestUri.AbsolutePath)
            {
                case ("GET", "/prefix/site.json"):
                    return Json(HttpStatusCode.OK, """{"site":{"id":7,"test":true,"currency":"EUR","relationship_invoicing_enabled":true}}""");
                case ("GET", "/prefix/product_families/handle:example-family/products.json"):
                    Assert.AreEqual("?page=1&per_page=200", query);
                    return Json(HttpStatusCode.OK, $$"""
                        [{"product":{{Product}}},
                         {"product":{"handle":"archived","archived_at":"2025-01-01T00:00:00Z","require_credit_card":false} },
                         {"product":{"handle":"card-required","archived_at":null,"require_credit_card":true} }]
                        """);
                case ("GET", "/prefix/customers/lookup.json"):
                    return _customerReference is not null && query == $"?reference={_customerReference}"
                        ? Json(HttpStatusCode.OK, CustomerEnvelope()) : Json(HttpStatusCode.NotFound, "{}");
                case ("POST", "/prefix/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var customer = body.RootElement.GetProperty("customer");
                        Assert.AreEqual("Test", customer.GetProperty("first_name").GetString());
                        Assert.AreEqual("Shopper", customer.GetProperty("last_name").GetString());
                        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                        _customerReference = customer.GetProperty("reference").GetString();
                    }
                    return Json(HttpStatusCode.OK, CustomerEnvelope());
                case ("POST", "/prefix/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionWrites);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual("example-pro", subscription.GetProperty("product_handle").GetString());
                        Assert.AreEqual(19L, subscription.GetProperty("customer_id").GetInt64());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        if (RejectCreate)
                            return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["provider-private"]}""");
                        StartedCreate.TrySetResult();
                        if (BlockCreate)
                            await FinishCreate.Task.WaitAsync(cancellationToken);
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }
                    return HideSubscription ? Json(HttpStatusCode.BadGateway, """{"errors":["provider-private"]}""")
                        : Json(HttpStatusCode.Created, SubscriptionEnvelope());
                case ("GET", "/prefix/subscriptions/lookup.json"):
                    return !HideSubscription && _subscriptionReference is not null && query == $"?reference={_subscriptionReference}"
                        ? Json(HttpStatusCode.OK, SubscriptionEnvelope()) : Json(HttpStatusCode.NotFound, "{}");
                case ("GET", "/prefix/customers/19/subscriptions.json"):
                    return Json(HttpStatusCode.OK, _subscriptionReference is not null ? $"[{SubscriptionEnvelope()}]" : "[]");
                default:
                    throw new InvalidOperationException("Unexpected Maxio request.");
            }
        }

        private string CustomerEnvelope() => $$"""{"customer":{"id":19,"reference":"{{_customerReference}}"} }""";

        private string SubscriptionEnvelope() => $$"""
            {"subscription":{"id":31,"state":"active","currency":"EUR","reference":"{{_subscriptionReference}}",
            "customer":{"id":19,"reference":"{{_customerReference}}"},"product":{{Product}},
            "product_price_in_cents":12000,"next_assessment_at":"2030-02-01T12:00:00Z"} }
            """;

        private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
