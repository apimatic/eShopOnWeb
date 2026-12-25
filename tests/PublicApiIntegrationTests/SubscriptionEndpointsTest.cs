using System;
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
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoUser = "demouser@microsoft.com";
    private const string AdminUser = "admin@microsoft.com";
    private const string PlanHandle = "monthly";
    private const int CatalogPrice = 1299;
    private const int SubscribedPrice = 1099;
    private const string NextAssessment = "2030-05-18T12:00:00Z";

    [TestMethod]
    public async Task SubscriptionRoutesRequireBearerAuthentication()
    {
        var maxio = new FakeMaxio();
        using var factory = new SubscriptionFactory(maxio);
        using var client = CreateClient(factory);

        using var plans = await client.GetAsync("/api/subscription-plans");
        using var create = await SignupAsync(client);
        using var mine = await client.GetAsync("/api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(0, maxio.RequestCount, "Anonymous requests must not reach Maxio.");
    }

    [TestMethod]
    public async Task ListsOnlyOfferedPlansWithSiteCurrency()
    {
        var maxio = new FakeMaxio();
        using var factory = new SubscriptionFactory(maxio);
        using var client = CreateClient(factory);
        await LoginAsync(client, DemoUser);

        using var response = await client.GetAsync("/api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plans = await ReadJsonAsync<Plan[]>(response);
        CollectionAssert.AreEqual(new[] { ExpectedPlan(CatalogPrice, "EUR") }, plans);
    }

    [TestMethod]
    [DataRow("unknown")]
    [DataRow("archived")]
    [DataRow("card-required")]
    public async Task UnavailablePlansDoNotCreateCustomersOrSubscriptions(string handle)
    {
        var maxio = new FakeMaxio();
        using var factory = new SubscriptionFactory(maxio);
        using var client = CreateClient(factory);
        await LoginAsync(client, DemoUser);

        using var response = await SignupAsync(client, handle);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, maxio.CustomerPosts);
        Assert.AreEqual(0, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentSignupCreatesOnceAndReplaysTheSameSubscription()
    {
        var maxio = new FakeMaxio { HoldFirstSubscription = true };
        using var factory = new SubscriptionFactory(maxio);
        using var client = CreateClient(factory);
        await LoginAsync(client, DemoUser);
        var firstRequest = SignupAsync(client);
        Task<HttpResponseMessage> racingRequest;
        try
        {
            await maxio.FirstSubscriptionPost.WaitAsync(TimeSpan.FromSeconds(10));
            racingRequest = SignupAsync(client);
        }
        finally
        {
            maxio.ReleaseFirstSubscription();
        }

        await Task.WhenAll(firstRequest, racingRequest);
        using var firstResponse = await firstRequest;
        using var racingResponse = await racingRequest;
        Assert.AreEqual(HttpStatusCode.Created, firstResponse.StatusCode);
        Assert.IsTrue(racingResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Conflict,
            $"The racing request returned {racingResponse.StatusCode}.");
        var created = await ReadJsonAsync<Subscription>(firstResponse);
        Assert.AreEqual(new Subscription(1001, ExpectedPlan(SubscribedPrice, "CAD"), "active",
            DateTimeOffset.Parse(NextAssessment)), created);
        if (racingResponse.StatusCode == HttpStatusCode.OK)
        {
            Assert.AreEqual(created, await ReadJsonAsync<Subscription>(racingResponse));
        }

        using var replay = await SignupAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(created, await ReadJsonAsync<Subscription>(replay));
        CollectionAssert.AreEqual(new[] { created }, await GetMineAsync(client));
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task MySubscriptionsAreScopedToTheImmutableSignedInUser()
    {
        var maxio = new FakeMaxio();
        using var factory = new SubscriptionFactory(maxio);
        using var demo = CreateClient(factory);
        using var admin = CreateClient(factory);
        await LoginAsync(demo, DemoUser);
        await LoginAsync(admin, AdminUser);

        using var demoResponse = await SignupAsync(demo);
        Assert.AreEqual(HttpStatusCode.Created, demoResponse.StatusCode);
        var demoSubscription = await ReadJsonAsync<Subscription>(demoResponse);
        Assert.AreEqual(0, (await GetMineAsync(admin)).Length);

        using var adminResponse = await SignupAsync(admin);
        Assert.AreEqual(HttpStatusCode.Created, adminResponse.StatusCode);
        var adminSubscription = await ReadJsonAsync<Subscription>(adminResponse);
        Assert.AreNotEqual(demoSubscription.Id, adminSubscription.Id);

        // Refresh the JWT after changing mutable identity fields; the billing identity must stay the same.
        const string renamedUser = "renamed-demo@example.invalid";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = await users.FindByNameAsync(DemoUser);
            Assert.IsNotNull(user);
            Assert.IsTrue((await users.SetUserNameAsync(user, renamedUser)).Succeeded);
            Assert.IsTrue((await users.SetEmailAsync(user, renamedUser)).Succeeded);
        }

        await LoginAsync(demo, renamedUser);
        CollectionAssert.AreEqual(new[] { demoSubscription }, await GetMineAsync(demo));
        CollectionAssert.AreEqual(new[] { adminSubscription }, await GetMineAsync(admin));
        Assert.AreEqual(2, maxio.CustomerPosts);
        Assert.AreEqual(2, maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UncertainSignupDoesNotResubmitAndCanReplayOnceMaxioConfirms()
    {
        var maxio = new FakeMaxio { LoseFirstSubscriptionResponse = true };
        using var factory = new SubscriptionFactory(maxio);
        using var client = CreateClient(factory);
        await LoginAsync(client, DemoUser);

        using var firstResponse = await SignupAsync(client);
        await AssertUnconfirmedAsync(firstResponse);
        Assert.AreEqual(1, maxio.SubscriptionPosts);

        // A subscription for this customer and plan without the signup reference is not confirmation.
        maxio.PublishUnrelatedSubscription();
        using var laterResponse = await SignupAsync(client);
        await AssertUnconfirmedAsync(laterResponse);
        Assert.AreEqual(1, maxio.SubscriptionPosts);

        maxio.PublishPendingSubscription();
        using var confirmed = await SignupAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, confirmed.StatusCode);
        Assert.AreEqual(1001L, (await ReadJsonAsync<Subscription>(confirmed)).Id);
        Assert.AreEqual(1, maxio.CustomerPosts);
        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

    private static async Task LoginAsync(HttpClient client, string username)
    {
        client.DefaultRequestHeaders.Authorization = null;
        using var response = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var login = await ReadJsonAsync<AuthenticateResponse>(response);
        Assert.IsTrue(login.Result, $"Login failed for seeded account {username}.");
        Assert.IsFalse(string.IsNullOrWhiteSpace(login.Token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private static Task<HttpResponseMessage> SignupAsync(HttpClient client, string handle = PlanHandle) =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = handle });

    private static async Task<Subscription[]> GetMineAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync<Subscription[]>(response);
    }

    private static async Task AssertUnconfirmedAsync(HttpResponseMessage response)
    {
        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.AreEqual(409, (await ReadJsonAsync<ProblemDetails>(response)).Status);
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response) where T : class =>
        await response.Content.ReadFromJsonAsync<T>() ?? throw new AssertFailedException("Missing JSON response body.");

    private static Plan ExpectedPlan(int price, string currency) =>
        new(PlanHandle, "Monthly subscription", "Billed every month", price, currency, 1, "month");

    private sealed record Plan(string Handle, string Name, string Description, int PriceInCents, string Currency,
        int Interval, string IntervalUnit);

    private sealed record Subscription(long Id, Plan Plan, string State, DateTimeOffset? NextBillingDate);

    private sealed class SubscriptionFactory(FakeMaxio maxio) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "not-a-real-api-key",
                    ["Maxio:Subdomain"] = "maxio-test",
                    ["Maxio:ProductFamilyHandle"] = "test-family",
                    ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl
                }));
            builder.ConfigureTestServices(services =>
            {
                var databaseId = Guid.NewGuid().ToString();
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase($"catalog-{databaseId}"));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase($"identity-{databaseId}"));
                services.AddHttpClient("Maxio").ConfigurePrimaryHttpMessageHandler(() => new MaxioHandler(maxio));
            });
        }
    }

    private sealed class MaxioHandler(FakeMaxio maxio) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            maxio.SendAsync(request, cancellationToken);
    }

    private sealed class FakeMaxio
    {
        public const string BaseUrl = "https://maxio-test.invalid/";
        private readonly object _sync = new();
        private readonly Dictionary<string, long> _customers = new();
        private readonly List<ProviderSubscription> _subscriptions = new();
        private readonly TaskCompletionSource _firstSubscriptionPost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirstSubscription = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ProviderSubscription? _pendingSubscription;
        private int _requestCount;
        private int _customerPosts;
        private int _subscriptionPosts;

        public bool HoldFirstSubscription { get; init; }
        public bool LoseFirstSubscriptionResponse { get; init; }
        public int RequestCount => Volatile.Read(ref _requestCount);
        public int CustomerPosts => Volatile.Read(ref _customerPosts);
        public int SubscriptionPosts => Volatile.Read(ref _subscriptionPosts);
        public Task FirstSubscriptionPost => _firstSubscriptionPost.Task;

        public void ReleaseFirstSubscription() => _releaseFirstSubscription.TrySetResult();

        public void PublishUnrelatedSubscription()
        {
            lock (_sync)
            {
                var pending = _pendingSubscription ?? throw new InvalidOperationException("No pending subscription.");
                _subscriptions.Add(pending with { Id = 2001, Reference = "another-signup" });
            }
        }

        public void PublishPendingSubscription()
        {
            lock (_sync)
            {
                _subscriptions.Add(_pendingSubscription ?? throw new InvalidOperationException("No pending subscription."));
                _pendingSubscription = null;
            }
        }

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _requestCount);
            var uri = request.RequestUri ?? throw new InvalidOperationException("Missing Maxio URI.");
            if (uri.GetLeftPart(UriPartial.Authority) != new Uri(BaseUrl).GetLeftPart(UriPartial.Authority))
            {
                throw new InvalidOperationException($"Unexpected Maxio host: {uri.Host}");
            }

            if (request.Method == HttpMethod.Get)
            {
                var query = QueryHelpers.ParseQuery(uri.Query);
                switch (uri.AbsolutePath)
                {
                    case "/site.json":
                        return Json(HttpStatusCode.OK, new { site = new { currency = "EUR", relationship_invoicing_enabled = true } });
                    case "/product_families/handle:test-family/products.json"
                        when query["page"] == "1" && query["per_page"] == "200":
                        return Json(HttpStatusCode.OK, new[]
                        {
                            new { product = Product(PlanHandle) },
                            new { product = Product("archived", archivedAt: "2020-01-01T00:00:00Z") },
                            new { product = Product("card-required", requireCreditCard: true) }
                        });
                    case "/customers/lookup.json":
                        var reference = query["reference"].ToString();
                        if (string.IsNullOrWhiteSpace(reference))
                        {
                            throw new InvalidOperationException("Customer lookup requires a reference.");
                        }

                        lock (_sync)
                        {
                            return _customers.TryGetValue(reference, out var id)
                                ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                                : Json(HttpStatusCode.NotFound, new { errors = new[] { "Customer not found" } });
                        }
                    default:
                        var segments = uri.AbsolutePath.Split('/');
                        if (segments is ["", "customers", var customer, "subscriptions.json"] &&
                            long.TryParse(customer, out var customerId))
                        {
                            lock (_sync)
                            {
                                return Json(HttpStatusCode.OK, _subscriptions.Where(s => s.CustomerId == customerId)
                                    .Select(SubscriptionBody).ToArray());
                            }
                        }
                        break;
                }
            }
            else if (request.Method == HttpMethod.Post && request.Content is not null)
            {
                var body = await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cancellationToken);
                switch (uri.AbsolutePath)
                {
                    case "/customers.json":
                        var reference = ReadReference(body.GetProperty("customer"));
                        lock (_sync)
                        {
                            var id = 100L + Interlocked.Increment(ref _customerPosts);
                            // Count duplicate customer POSTs even if Maxio rejects the duplicate reference.
                            return _customers.TryAdd(reference, id)
                                ? Json(HttpStatusCode.Created, new { customer = new { id, reference } })
                                : Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Duplicate reference" } });
                        }
                    case "/subscriptions.json":
                        var signup = body.GetProperty("subscription");
                        var customerId = signup.GetProperty("customer_id").GetInt64();
                        var productHandle = signup.GetProperty("product_handle").GetString();
                        Assert.AreEqual("remittance", signup.GetProperty("payment_collection_method").GetString());
                        lock (_sync)
                        {
                            if (!_customers.ContainsValue(customerId) || productHandle != PlanHandle)
                            {
                                throw new InvalidOperationException("Unexpected customer or plan in subscription signup.");
                            }
                        }

                        var signupReference = ReadReference(signup);
                        var postNumber = Interlocked.Increment(ref _subscriptionPosts);
                        if (postNumber == 1)
                        {
                            _firstSubscriptionPost.TrySetResult();
                            if (HoldFirstSubscription)
                            {
                                await _releaseFirstSubscription.Task.WaitAsync(cancellationToken);
                            }
                        }

                        var subscription = new ProviderSubscription(1000L + postNumber, customerId, signupReference);
                        lock (_sync)
                        {
                            if (postNumber == 1 && LoseFirstSubscriptionResponse)
                            {
                                _pendingSubscription = subscription;
                                throw new HttpRequestException("Simulated connection loss after sending the subscription POST.");
                            }

                            // Do not deduplicate subscription POSTs in the fake; the application must prevent them.
                            _subscriptions.Add(subscription);
                        }
                        return Json(HttpStatusCode.Created, SubscriptionBody(subscription));
                }
            }

            throw new InvalidOperationException($"Unexpected Maxio request: {request.Method} {uri.PathAndQuery}");
        }

        private static string ReadReference(JsonElement body) =>
            body.GetProperty("reference").GetString() is { Length: > 0 } reference
                ? reference
                : throw new InvalidOperationException("Maxio request requires a reference.");

        private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
            new(status) { Content = JsonContent.Create(body) };

        private static object Product(string handle, string? archivedAt = null, bool requireCreditCard = false) => new
        {
            handle,
            name = "Monthly subscription",
            description = "Billed every month",
            price_in_cents = CatalogPrice,
            interval = 1,
            interval_unit = "month",
            archived_at = archivedAt,
            require_credit_card = requireCreditCard
        };

        private static object SubscriptionBody(ProviderSubscription signup) => new
        {
            subscription = new
            {
                id = signup.Id,
                customer = new { id = signup.CustomerId },
                reference = signup.Reference,
                state = "active",
                currency = "CAD",
                product_price_in_cents = SubscribedPrice,
                next_assessment_at = NextAssessment,
                product = Product(PlanHandle)
            }
        };

        private sealed record ProviderSubscription(long Id, long CustomerId, string Reference);
    }
}
