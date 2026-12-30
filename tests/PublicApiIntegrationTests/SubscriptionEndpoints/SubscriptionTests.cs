using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _app = ProgramTest.CreateApplication().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                var database = Guid.NewGuid().ToString();
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase(database + "-catalog").Options);
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(database + "-identity").Options);
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
    }

    [TestCleanup]
    public void Cleanup()
    {
        _client?.Dispose();
        _app?.Dispose();
    }

    private async Task LoginAsync(string name = "demouser")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username = name + "@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "starter") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle });

    [TestMethod]
    public async Task CookieAloneCannotUseAnyBillingEndpoint()
    {
        await LoginAsync();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyOfferedPlansCanBePurchased()
    {
        await LoginAsync();
        _billing.Paged = true;
        var plans = await _client.GetFromJsonAsync<PlansResponse>("/api/subscription-plans");
        Assert.AreEqual("starter", plans!.Plans.Single().Handle);
        Assert.AreEqual(1250L, plans.Plans.Single().PriceInCents);
        foreach (var handle in new[] { "archived", "other", "unknown", " ", "card-required" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        var forged = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "starter", customerId = 23 });
        Assert.AreEqual(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.AreEqual(0, _billing.CustomerWrites);
    }

    [TestMethod]
    public async Task DoubleClickAndReplayReturnOneEnrollmentAndAccountReadsLiveState()
    {
        await LoginAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => SubscribeAsync()));
        Assert.AreEqual(1, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(results.All(r => r.IsSuccessStatusCode || r.StatusCode == HttpStatusCode.Conflict));

        var replay = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var created = (await replay.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription;
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(1250L, created.Plan.PriceInCents);
        Assert.AreEqual(DateTimeOffset.Parse("2030-07-01T00:00:00Z"), created.NextBillingDate);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);

        _billing.State = "paused";
        var mine = await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual("paused", mine!.Subscriptions.Single().State);
        Assert.AreEqual(created.Id, mine.Subscriptions.Single().Id);
        await LoginAsync("admin");
        var other = await _client.GetFromJsonAsync<SubscriptionsResponse>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentsForExistingCustomerSendOnePost()
    {
        await LoginAsync();
        _billing.HoldEnrollment = true;
        var first = SubscribeAsync();
        await _billing.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        }
        finally
        {
            _billing.Continue.TrySetResult();
        }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task PageCapNeverReturnsAnIncompleteCatalog()
    {
        await LoginAsync();
        _billing.RepeatPage = true;
        var response = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.AreEqual(50, _billing.Requests);
    }

    [TestMethod]
    public async Task RecoversBothWritesAfterLostResponses()
    {
        await LoginAsync();
        _billing.DropResponses = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(72, (await response.Content.ReadFromJsonAsync<SubscribeResponse>())!.Subscription.Id);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RejectedEnrollmentReleasesClaimAndRedactsErrors()
    {
        await LoginAsync();
        _billing.Reject = true;
        var response = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("sensitive"));
        _billing.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.CustomerWrites);
        Assert.AreEqual(2, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnsettledWriteIsNotRetried()
    {
        await LoginAsync();
        _billing.Unavailable = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionWrites);
    }

    [TestMethod]
    public async Task InvalidSuccessEnvelopeIsNotAnEmptyCatalog()
    {
        await LoginAsync();
        _billing.Malformed = true;
        var response = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("billing.invalid"));
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool DropResponses, Reject, Malformed, Unavailable, Paged, RepeatPage, HoldEnrollment;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string State = "active";
        private volatile string? _reference;
        private volatile bool _subscribed;

        private static object Product(string handle = "starter", string family = "test-family") => new
        {
            handle, name = "Starter", price_in_cents = 1250, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = handle == "card-required",
            archived_at = handle == "archived" ? "2024-01-01T00:00:00Z" : null
        };

        private object Customer => new { customer = new { id = 23, reference = _reference } };
        private object Enrollment => new
        {
            subscription = new
            {
                id = 72, product = Product(), customer = new { id = 23 }, state = State,
                next_assessment_at = "2030-07-01T00:00:00Z", currency = "USD"
            }
        };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var query = QueryHelpers.ParseQuery(uri.Query);

            switch (request.Method.Method, uri.AbsolutePath)
            {
                case ("GET", "/test/products.json"):
                    if (Malformed) return Json(new[] { new { unexpected = true } });
                    if (RepeatPage || (Paged && query["page"] == "1"))
                        return Json(Enumerable.Repeat(new { product = Product("other", "another-family") }, 200));
                    return Json(new[] { new { product = Product() }, new { product = Product("archived") },
                        new { product = Product("card-required") } });

                case ("GET", "/test/customers/lookup.json"):
                    return _reference != null && query["reference"] == _reference
                        ? Json(Customer) : Json(new { }, HttpStatusCode.NotFound);

                case ("POST", "/test/customers.json"):
                    Interlocked.Increment(ref CustomerWrites);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var customer = body.RootElement.GetProperty("customer");
                        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                        await Task.Delay(50, ct);
                        _reference = customer.GetProperty("reference").GetString();
                    }
                    if (DropResponses) throw new HttpRequestException("lost response");
                    return Json(Customer, HttpStatusCode.Created);

                case ("GET", "/test/customers/23/subscriptions.json"):
                    return Json(_subscribed ? new[] { Enrollment } : Array.Empty<object>());

                case ("POST", "/test/subscriptions.json"):
                    if (Interlocked.Increment(ref SubscriptionWrites) == 1 && HoldEnrollment)
                    {
                        Started.TrySetResult();
                        await Continue.Task.WaitAsync(ct);
                    }
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                    {
                        var sub = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual(23, sub.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual("starter", sub.GetProperty("product_handle").GetString());
                        Assert.AreEqual("remittance", sub.GetProperty("payment_collection_method").GetString());
                    }
                    if (Reject) return Json(new { errors = new[] { "sensitive" } }, HttpStatusCode.UnprocessableEntity);
                    if (Unavailable) return Json(new { }, HttpStatusCode.ServiceUnavailable);
                    _subscribed = true;
                    if (DropResponses) throw new HttpRequestException("lost response");
                    return Json(Enrollment, HttpStatusCode.Created);

                default:
                    throw new InvalidOperationException("Unexpected SDK request");
            }
        }
    }
}
