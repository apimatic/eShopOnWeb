using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private const string Plans = "api/subscription-plans";
    private const string Subscribe = "api/subscriptions";
    private const string Mine = "api/my-subscriptions";
    private static readonly object _choice = new { productHandle = "monthly" };
    private readonly BillingHandler _handler = new();
    private WebApplicationFactory<Program> _app = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        var database = Guid.NewGuid().ToString();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(database));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _handler);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Stop()
    {
        _client?.Dispose();
        _app.Dispose();
    }

    [TestMethod]
    public async Task RequiresBearerOnAllRoutes()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.PostAsJsonAsync(Subscribe, _choice)).StatusCode);
        Assert.AreEqual(0, _handler.Requests);
    }

    [TestMethod]
    public async Task OnlyListedHandlesAreAcceptedAndCallerCannotSupplyIdentity()
    {
        var catalog = await _client.GetFromJsonAsync<ListPlansResponse>(Plans);
        Assert.AreEqual("monthly", catalog!.Plans.Single().Handle);
        Assert.IsFalse(catalog.IsTruncated);
        foreach (var body in new object[] { new { }, new { productHandle = " " }, new { productHandle = "unlisted" },
            new { productHandle = "archived" }, new { productHandle = "foreign" }, new { productHandle = "monthly", customerId = 42 } })
        {
            var response = await _client.PostAsJsonAsync(Subscribe, body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.AreEqual(0, _handler.CustomerWrites);
        Assert.AreEqual(0, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task EnrollmentIsScopedAndRereadsTheCurrentProviderState()
    {
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
        Assert.AreEqual(0, _handler.CustomerWrites);
        var result = await EnrollAsync();
        Assert.IsTrue(result.Created);
        Assert.AreEqual(4599L, result.Subscription.Plan.PriceInCents);
        Assert.AreEqual("month", result.Subscription.Plan.IntervalUnit);
        Assert.AreEqual(DateTimeOffset.Parse("2030-09-01T00:00:00Z"), result.Subscription.NextBillingDate);
        _handler.State = "paused";
        var retry = await EnrollAsync();
        Assert.IsFalse(retry.Created);
        Assert.AreEqual(result.Subscription.Id, retry.Subscription.Id);
        Assert.AreEqual("paused", retry.Subscription.State);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        var mine = await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine);
        Assert.AreEqual(retry.Subscription, mine!.Subscriptions.Single());
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(0, (await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine))!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesBothDroppedWriteResponsesWithoutReposting()
    {
        _handler.DropResponses = true;
        var enrollment = await EnrollAsync();
        Assert.AreEqual("active", enrollment.Subscription.State);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        Assert.IsFalse((await EnrollAsync()).Created);
    }

    [TestMethod]
    public async Task PendingWriteIsNotResentAndLaterAccountReadConfirmsIt()
    {
        _handler.HideSubscription = true;
        _handler.DropResponses = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Subscribe, _choice)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Subscribe, _choice)).StatusCode);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
        _handler.HideSubscription = false;
        var mine = await _client.GetFromJsonAsync<MySubscriptionsResponse>(Mine);
        Assert.AreEqual(51, mine!.Subscriptions.Single().Id);
        using var scope = _app.Services.CreateScope();
        var claims = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>().BillingClaims;
        Assert.AreEqual(2, await claims.CountAsync(c => c.ProviderId != null));
    }

    [TestMethod]
    public async Task ReadsPastTheFirstPageToValidateTheSelectedPlan()
    {
        _handler.FullFirstPage = true;
        var catalog = await _client.GetFromJsonAsync<ListPlansResponse>(Plans);
        Assert.AreEqual(201, catalog!.Plans.Count);
        Assert.IsFalse(catalog.IsTruncated);
        Assert.IsTrue((await EnrollAsync()).Created);
    }

    [TestMethod]
    public async Task ConfirmedRejectionReleasesClaimAndDoesNotLeakErrorBody()
    {
        _handler.RefuseSubscription = true;
        var result = await _client.PostAsJsonAsync(Subscribe, _choice);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
        _handler.RefuseSubscription = false;
        Assert.IsTrue((await EnrollAsync()).Created);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(2, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConcurrentPostsCannotBothReachEitherCreate()
    {
        _handler.PauseWrites = true;
        var first = EnrollAsync();
        await _handler.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Subscribe, _choice)).StatusCode);
        _handler.CustomerContinue.SetResult();
        await _handler.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync(Subscribe, _choice)).StatusCode);
        _handler.SubscriptionContinue.SetResult();
        Assert.IsTrue((await first).Created);
        Assert.AreEqual(1, _handler.CustomerWrites);
        Assert.AreEqual(1, _handler.SubscriptionWrites);
    }

    [TestMethod]
    public async Task InvalidProviderSuccessIsSanitized()
    {
        _handler.InvalidProducts = true;
        var result = await _client.GetAsync(Plans);
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("sensitive"));
    }

    private async Task<SubscribeResponse> EnrollAsync()
    {
        var result = await _client.PostAsJsonAsync(Subscribe, _choice);
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode, await result.Content.ReadAsStringAsync());
        return (await result.Content.ReadFromJsonAsync<SubscribeResponse>())!;
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int Requests;
        public int CustomerWrites;
        public int SubscriptionWrites;
        public bool DropResponses;
        public bool HideSubscription;
        public bool FullFirstPage;
        public bool RefuseSubscription;
        public bool InvalidProducts;
        public bool PauseWrites;
        public string State = "active";
        public readonly TaskCompletionSource CustomerStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CustomerContinue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SubscriptionStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource SubscriptionContinue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _customerRef;
        private string? _subscriptionRef;

        private static object Product(string handle = "monthly", string family = "test-family", string? archived = null) =>
            new { handle, name = "Monthly", price_in_cents = 4599, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, archived_at = archived };

        private object Customer => new { id = 17, reference = _customerRef };
        private object Subscription => new { subscription = new { id = 51, customer = Customer, reference = _subscriptionRef,
            product = Product(), state = State, currency = "USD", next_assessment_at = "2030-09-01T00:00:00Z" } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Requests);
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            if (request.Method == HttpMethod.Get)
            {
                if (path == "/gateway/product_families/handle:test-family/products.json")
                {
                    if (InvalidProducts)
                        return Json(new[] { new { unexpected = "sensitive" } });
                    if (FullFirstPage && QueryHelpers.ParseQuery(uri.Query)["page"] == "1")
                        return Json(Enumerable.Range(1, 200).Select(i => new { product = Product($"other-{i}") }));
                    return Json(new[] { new { product = Product() }, new { product = Product("foreign", "other") },
                        new { product = Product("archived", archived: "2021-01-01T00:00:00Z") } });
                }
                if (path == "/gateway/customers/lookup.json")
                    return _customerRef != null && QueryHelpers.ParseQuery(uri.Query)["reference"] == _customerRef
                        ? Json(new { customer = Customer }) : new HttpResponseMessage(HttpStatusCode.NotFound);
                if (path == "/gateway/customers/17/subscriptions.json")
                    return Json(_subscriptionRef == null || HideSubscription ? Array.Empty<object>() : new[] { Subscription });
                throw new AssertFailedException("Unexpected billing GET");
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (path == "/gateway/customers.json")
            {
                Interlocked.Increment(ref CustomerWrites);
                if (PauseWrites)
                {
                    CustomerStarted.TrySetResult();
                    await CustomerContinue.Task.WaitAsync(ct);
                }
                var customer = body.GetProperty("customer");
                Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                _customerRef = customer.GetProperty("reference").GetString();
                if (DropResponses) throw new HttpRequestException();
                return Json(new { customer = Customer });
            }

            Assert.AreEqual("/gateway/subscriptions.json", path);
            Interlocked.Increment(ref SubscriptionWrites);
            if (PauseWrites)
            {
                SubscriptionStarted.TrySetResult();
                await SubscriptionContinue.Task.WaitAsync(ct);
            }
            if (RefuseSubscription)
                return Json(new { errors = new[] { "sensitive" } }, HttpStatusCode.UnprocessableEntity);
            var subscription = body.GetProperty("subscription");
            Assert.AreEqual("monthly", subscription.GetProperty("product_handle").GetString());
            Assert.AreEqual(17, subscription.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
            _subscriptionRef = subscription.GetProperty("reference").GetString();
            if (DropResponses) throw new HttpRequestException();
            return Json(Subscription);
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
