using System;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _stub = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                var database = Guid.NewGuid().ToString();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(database).Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _stub);
            });
        });
        _client = _app.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _app.Dispose();
    }

    private async Task SignIn(string name = "demouser@microsoft.com")
    {
        var login = await _client.PostAsJsonAsync("api/authenticate", new { username = name, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private Task<HttpResponseMessage> Subscribe() => _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly" });

    [TestMethod]
    public async Task RequiresBearerEvenWithIdentityCookie()
    {
        await SignIn();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, _stub.Requests);
    }

    [TestMethod]
    public async Task OffersOnlyCurrentFamilyAndRejectsUntrustedInputBeforeAnyWrite()
    {
        await SignIn();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1789, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "  ", "other", "retired", "missing" })
        {
            var rejected = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        var spoof = await _client.PostAsJsonAsync("api/subscriptions", new { productHandle = "monthly", userId = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _stub.CustomerPosts + _stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneEnrollmentAndReadsLiveStateOnlyForOwner()
    {
        await SignIn();
        _stub.SlowWrites = true;
        var results = await Task.WhenAll(Subscribe(), Subscribe(), Subscribe());
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        foreach (var response in results)
        {
            var item = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(89, item.GetProperty("id").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual(1789, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual(2031, item.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        }
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.CustomerPosts);
        Assert.AreEqual(1, _stub.SubscriptionPosts);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.ProviderId != null));
        _stub.State = "paused";
        var mine = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual("paused", mine.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        await SignIn("admin@microsoft.com");
        var theirs = await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ReplayWaitsForPendingSignupToGetItsBillingDate()
    {
        await SignIn();
        _stub.PublishPending = true;
        var first = Subscribe();
        await _stub.Pending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var replay = await Subscribe();
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var result = (await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("active", result.GetProperty("state").GetString());
        Assert.AreEqual(1, _stub.SubscriptionPosts);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task RecoversDroppedWriteResponseByReference(string operation)
    {
        await SignIn();
        _stub.Drop = operation;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _stub.CustomerPosts);
        Assert.AreEqual(1, _stub.SubscriptionPosts);
    }

    [TestMethod]
    public async Task UnknownWriteIsNotRepeatedAndDefinitiveRefusalReleasesClaim()
    {
        await SignIn();
        _stub.Refuse = true;
        var refusal = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refusal.StatusCode);
        Assert.IsFalse((await refusal.Content.ReadAsStringAsync()).Contains("private"));
        _stub.Refuse = false;
        _stub.Drop = "subscription";
        _stub.HideSubscription = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        _stub.HideSubscription = false;
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var claim = await db.BillingClaims.SingleAsync(c => c.ProductHandle == "monthly");
        Assert.IsNull(claim.ProviderId);
        claim.CheckAfter = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        var service = scope.ServiceProvider.GetRequiredService<Microsoft.eShopWeb.PublicApi.Billing.SubscriptionService>();
        await service.ReconcileAsync(CancellationToken.None);
        Assert.AreEqual(89, claim.ProviderId);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(2, _stub.SubscriptionPosts);
        Assert.AreEqual(1, _stub.CustomerPosts);
    }

    [TestMethod]
    public async Task MalformedCustomerLookupDoesNotCreateOrExposeProviderDetails()
    {
        await SignIn();
        _stub.BrokenLookup = true;
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private"));
        Assert.AreEqual(0, _stub.CustomerPosts);
    }

    [TestMethod]
    public async Task RefusesToSellFromATruncatedCatalog()
    {
        await SignIn();
        _stub.EndlessPages = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(50, _stub.Requests);
        Assert.AreEqual(0, _stub.CustomerPosts + _stub.SubscriptionPosts);
    }

    private sealed class BillingStub : HttpMessageHandler
    {
        public bool EndlessPages, PublishPending;
        public readonly TaskCompletionSource Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Requests, CustomerPosts, SubscriptionPosts;
        public bool SlowWrites, Refuse, HideSubscription, BrokenLookup;
        public string? Drop;
        public string State = "active";
        private volatile string? _customer, _subscription;

        private static object Product(string handle, string family = "test-family", string? archived = null) => new
        {
            handle, name = "Example", price_in_cents = 1789, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, archived_at = archived
        };
        private object Customer => new { id = 67, reference = _customer };
        private object Subscription => new
        {
            subscription = new { id = 89, reference = _subscription, customer = Customer, product = Product("monthly"),
                state = State, next_assessment_at = State == "pending" ? null : "2031-02-03T04:05:06Z", currency = "EUR" }
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.IsTrue(Convert.ToBase64String(Encoding.UTF8.GetBytes("offline-test:x")) == request.Headers.Authorization?.Parameter);
            HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
                new(status) { Content = JsonContent.Create(body), RequestMessage = request };
            QueryHelpers.ParseQuery(uri.Query).TryGetValue("reference", out var values);
            var reference = values.ToString();
            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/mock/products.json"):
                    if (EndlessPages)
                    {
                        Assert.AreEqual(Requests.ToString(), QueryHelpers.ParseQuery(uri.Query)["page"].ToString());
                        return Reply(Enumerable.Repeat(new { product = Product("monthly") }, 200).ToArray());
                    }
                    return Reply(new[] { new { product = Product("monthly") }, new { product = Product("other", "foreign") },
                        new { product = Product("retired", archived: "2020-01-01T00:00:00Z") } });
                case ("GET", "/mock/customers/lookup.json"):
                    if (BrokenLookup) return Reply(new { customer = "private" });
                    return reference == _customer ? Reply(new { customer = Customer }) : Reply(new { }, HttpStatusCode.NotFound);
                case ("POST", "/mock/customers.json"):
                    Interlocked.Increment(ref CustomerPosts);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    if (SlowWrites) await Task.Delay(100, ct);
                    _customer = customer.GetProperty("reference").GetString();
                    if (Drop == "customer") throw new HttpRequestException("reset");
                    return Reply(new { customer = Customer }, HttpStatusCode.Created);
                case ("GET", "/mock/subscriptions/lookup.json"):
                    return !HideSubscription && reference == _subscription ? Reply(Subscription) : Reply(new { }, HttpStatusCode.NotFound);
                case ("POST", "/mock/subscriptions.json"):
                    Interlocked.Increment(ref SubscriptionPosts);
                    var item = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(67, item.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", item.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", item.GetProperty("payment_collection_method").GetString());
                    if (Refuse) return Reply(new { errors = new[] { "private" } }, HttpStatusCode.UnprocessableEntity);
                    if (SlowWrites) await Task.Delay(100, ct);
                    _subscription = item.GetProperty("reference").GetString();
                    if (PublishPending)
                    {
                        State = "pending";
                        Pending.SetResult();
                        await Task.Delay(250, ct);
                        State = "active";
                    }
                    if (Drop == "subscription") throw new HttpRequestException("reset");
                    return Reply(Subscription, HttpStatusCode.Created);
                case ("GET", "/mock/customers/67/subscriptions.json"):
                    return Reply(new[] { Subscription });
                default: throw new InvalidOperationException("Unexpected billing operation");
            }
        }
    }
}
