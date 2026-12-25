using System;
using System.Collections.Concurrent;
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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task RequiresJwtAndOnlyListsEligiblePlansInTheConfiguredFamily()
    {
        using var maxio = new MaxioStub();
        using var app = Start(maxio);
        using var client = CreateClient(app);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/subscription-plans")).StatusCode);

        await Login(client);
        var list = await client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        var plan = list.GetProperty("plans").EnumerateArray().Single();
        Assert.AreEqual("team-monthly", plan.GetProperty("handle").GetString());
        Assert.AreEqual(7200L, plan.GetProperty("priceInCents").GetInt64());
        Assert.AreEqual("CAD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/subscriptions", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "other-plan" })).StatusCode);
        Assert.AreEqual(0, maxio.SubscriptionPosts);
        Assert.AreEqual(0, maxio.CustomerCount);
    }

    [TestMethod]
    public async Task ConcurrentSignupDoesNotDuplicateAndAnotherShopperCannotSeeIt()
    {
        using var maxio = new MaxioStub { PauseCreate = true };
        using var app = Start(maxio);
        using var client = CreateClient(app);
        await Login(client);
        Assert.AreEqual(0, (await client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions")).GetProperty("subscriptions").GetArrayLength());

        var first = Subscribe(client);
        try
        {
            await maxio.EnterCreate.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var duplicate = await Subscribe(client);
            Assert.AreEqual(HttpStatusCode.Accepted, duplicate.StatusCode);
        }
        finally
        {
            maxio.ContinueCreate.TrySetResult(true);
        }
        using var created = await first;
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(7100L, subscription.GetProperty("priceInCents").GetInt64(), "Use subscribed price, not catalog price.");
        Assert.AreEqual(new DateTimeOffset(2030, 2, 1, 0, 0, 0, TimeSpan.Zero), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());

        using var replay = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(subscription.GetProperty("id").GetInt64(), (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64());
        var mine = await client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, maxio.SubscriptionPosts);
        Assert.AreEqual(1, maxio.CustomerCount);

        using var other = CreateClient(app);
        await Login(other, "admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<JsonElement>("/api/my-subscriptions?customerId=1");
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnknownCreateOutcomeIsReconciledWithoutSendingAnotherPost(bool committed)
    {
        using var maxio = new MaxioStub { FailCreate = true, CommitBeforeFailure = committed };
        using var app = Start(maxio);
        using var client = CreateClient(app);
        await Login(client);
        var expected = committed ? HttpStatusCode.OK : HttpStatusCode.Accepted;
        Assert.AreEqual(expected, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(expected, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ExplicitRejectionDoesNotExposeProviderErrorAndCanBeRetried()
    {
        using var maxio = new MaxioStub { RejectCreate = true };
        using var app = Start(maxio);
        using var client = CreateClient(app);
        await Login(client);
        using var rejected = await Subscribe(client);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("internal error detail", StringComparison.Ordinal));
        maxio.RejectCreate = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client)).StatusCode);
        Assert.AreEqual(2, maxio.SubscriptionPosts);
        Assert.AreEqual(1, maxio.CustomerCount);
    }

    private static WebApplicationFactory<Program> Start(MaxioStub maxio) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Testing")
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Authentication:JwtSigningKey"] = Guid.NewGuid().ToString(),
                ["Maxio:ApiKey"] = "test-fixture-key",
                ["Maxio:Subdomain"] = "not-used",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/proxy"
            }))
            .ConfigureServices(services => services.Configure<HttpClientFactoryOptions>("MaxioClient", options =>
                options.HttpMessageHandlerBuilderActions.Add(handler => handler.PrimaryHandler = maxio))));

    private static HttpClient CreateClient(WebApplicationFactory<Program> app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        HandleCookies = false
    });

    private static async Task Login(HttpClient client, string username = "demouser@microsoft.com")
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.IsTrue(auth.GetProperty("result").GetBoolean());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "team-monthly" });

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, Customer> _customers = new();
        private readonly ConcurrentDictionary<string, object> _subscriptions = new();
        private int _subscriptionPosts;

        public bool PauseCreate { get; init; }
        public bool FailCreate { get; init; }
        public bool CommitBeforeFailure { get; init; }
        public bool RejectCreate { get; set; }
        public readonly TaskCompletionSource<bool> EnterCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> ContinueCreate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SubscriptionPosts => _subscriptionPosts;
        public int CustomerCount => _customers.Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.invalid", uri.Host);
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-fixture-key:x")), request.Headers.Authorization?.ToString());
            Assert.IsTrue(request.Headers.Accept.Any(a => a.MediaType == "application/json"));
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(uri.Query);
            var path = uri.AbsolutePath;
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/proxy/site.json" => Ok(new { site = new { id = 44, currency = "CAD" } }),
                    "/proxy/product_families.json" => Ok(new[] { new { product_family = new { id = 74, handle = "test-family" } } }),
                    "/proxy/product_families/74/products.json" => Ok(new[] { Product("team-monthly"), Product("other-plan", "elsewhere"), Product("card-plan", requireCard: true), Product("archived", archived: true) }.Select(product => new { product })),
                    "/proxy/products/handle/team-monthly.json" => Ok(new { product = Product("team-monthly") }),
                    "/proxy/products/handle/other-plan.json" => Ok(new { product = Product("other-plan", "elsewhere") }),
                    "/proxy/customers.json" => Ok(_customers.TryGetValue(query["q"].ToString(), out var customer) ? new[] { new { customer } } : []),
                    "/proxy/subscriptions/lookup.json" => _subscriptions.TryGetValue(query["reference"].ToString(), out var subscription) ? Ok(subscription) : new(HttpStatusCode.NotFound),
                    "/proxy/customers/1/subscriptions.json" => Ok(_subscriptions.Values.ToArray()),
                    _ => throw new InvalidOperationException("Unexpected Maxio GET: " + path)
                };
            }

            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (path == "/proxy/customers.json")
            {
                var data = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", data.GetProperty("email").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(data.GetProperty("first_name").GetString()));
                Assert.IsFalse(string.IsNullOrWhiteSpace(data.GetProperty("last_name").GetString()));
                var reference = data.GetProperty("reference").GetString()!;
                var customer = new Customer(1, reference);
                return _customers.TryAdd(reference, customer) ? Ok(new { customer }) : new(HttpStatusCode.UnprocessableEntity);
            }

            Assert.AreEqual("/proxy/subscriptions.json", path);
            var signup = body.GetProperty("subscription");
            Assert.AreEqual("team-monthly", signup.GetProperty("product_handle").GetString());
            Assert.AreEqual(1L, signup.GetProperty("customer_id").GetInt64());
            Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
            Interlocked.Increment(ref _subscriptionPosts);
            EnterCreate.TrySetResult(true);
            if (PauseCreate)
                await ContinueCreate.Task.WaitAsync(ct);
            if (RejectCreate)
                return new(HttpStatusCode.UnprocessableEntity) { Content = JsonContent.Create(new { errors = new[] { "internal error detail" } }) };

            var created = new { subscription = new
            {
                id = 13L, reference = signup.GetProperty("reference").GetString()!, state = "active", currency = "CAD",
                product_price_in_cents = 7100, current_period_ends_at = "2030-02-01T00:00:00Z",
                customer = _customers.Values.Single(), product = Product("team-monthly")
            } };
            if (!FailCreate || CommitBeforeFailure)
                _subscriptions[created.subscription.reference] = created;
            return FailCreate ? new(HttpStatusCode.InternalServerError) : new(HttpStatusCode.Created) { Content = JsonContent.Create(created) };
        }

        private static object Product(string handle, string family = "test-family", bool requireCard = false, bool archived = false) => new
        {
            handle, name = handle, interval = 1, interval_unit = "month", price_in_cents = 7200,
            require_credit_card = requireCard, archived_at = archived ? "2020-01-01T00:00:00Z" : null,
            product_family = new { id = 74, handle = family }
        };

        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };
        private sealed record Customer(long Id, string Reference);
    }
}
