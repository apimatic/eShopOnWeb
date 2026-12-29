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
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Billing;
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
        var database = Guid.NewGuid().ToString();
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase(database).Options);
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => _stub);
            }));
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false
        });
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _app.Dispose();
    }

    private async Task LoginAsync(string username = "demouser@microsoft.com")
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(login!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
    }

    private Task<HttpResponseMessage> SubscribeAsync(string handle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = handle, customerId = 123, userId = "other" });

    private Task<SubscriptionList?> MineAsync() => _client.GetFromJsonAsync<SubscriptionList>("/api/my-subscriptions");

    [TestMethod]
    public async Task RequiresBearerBeforeContactingBilling()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _stub.Calls);
    }

    [TestMethod]
    public async Task OffersOnlyAvailableFamilyPlansAndRejectsForgedHandlesBeforeWrites()
    {
        await LoginAsync();
        var result = await _client.GetFromJsonAsync<PlanList>("/api/subscription-plans");
        Assert.AreEqual(new Plan("monthly", "Monthly", 2500, 1, "month"), result!.Plans.Single());
        Assert.IsFalse(result.IsTruncated);
        foreach (var handle in new[] { "", " ", "unlisted", "archived", "outside", "card" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await SubscribeAsync(handle)).StatusCode);
        Assert.AreEqual(0, _stub.CustomerWrites);
        Assert.AreEqual(0, _stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task PagesBeforeFilteringAndSignalsTruncation()
    {
        await LoginAsync();
        _stub.FullPages = 1;
        var result = await _client.GetFromJsonAsync<PlanList>("/api/subscription-plans");
        Assert.AreEqual("monthly", result!.Plans.Single().ProductHandle);
        Assert.IsFalse(result.IsTruncated);
        _stub.FullPages = 50;
        result = await _client.GetFromJsonAsync<PlanList>("/api/subscription-plans");
        Assert.IsTrue(result!.IsTruncated);
        Assert.AreEqual(0, result.Plans.Count);
    }

    [TestMethod]
    public async Task ReplaysEnrollmentAndReadsLiveStateEvenWithoutLocalRows()
    {
        await LoginAsync();
        Assert.AreEqual(0, (await MineAsync())!.Subscriptions.Count);
        var first = (await SubscribeAsync()).EnsureSuccessStatusCode();
        var subscription = await first.Content.ReadFromJsonAsync<SubscriptionDetails>();
        Assert.AreEqual(2100L, subscription!.Plan.PriceInCents);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual("EUR", subscription.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2030-07-15T01:00:00Z"), subscription.NextBillingDate);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(x => x.ProviderId.HasValue));
        db.RemoveRange(db.BillingClaims);
        await db.SaveChangesAsync();

        _stub.State = "paused";
        Assert.AreEqual("paused", (await MineAsync())!.Subscriptions.Single().State);
        var replay = (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(subscription.Id, (await replay.Content.ReadFromJsonAsync<SubscriptionDetails>())!.Id);
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(1, _stub.SubscriptionWrites);
        await LoginAsync("admin@microsoft.com");
        Assert.AreEqual(0, (await MineAsync())!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ConcurrentRequestsReserveBeforeSending(string pauseAt)
    {
        await LoginAsync();
        _stub.PauseAt = pauseAt;
        var first = SubscribeAsync();
        await _stub.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        }
        finally
        {
            _stub.Resume.SetResult();
        }
        (await first).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(1, _stub.SubscriptionWrites);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task RecoversLostResponseWithoutResending(string operation)
    {
        await LoginAsync();
        _stub.DropAfterCommit = operation;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, (await MineAsync())!.Subscriptions.Count);
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(1, _stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task AmbiguousWriteStaysReservedWhenProviderStillShowsNoSubscription()
    {
        await LoginAsync();
        _stub.Unavailable = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync()).StatusCode);
        _stub.Unavailable = false;
        Assert.AreEqual(HttpStatusCode.Conflict, (await SubscribeAsync()).StatusCode);
        Assert.AreEqual(1, _stub.SubscriptionWrites);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        Assert.AreEqual(1, await db.BillingClaims.CountAsync(x => x.ProviderId == null));
    }

    [TestMethod]
    public async Task RefusalIsSanitizedAndReleasesReservation()
    {
        await LoginAsync();
        _stub.Refuse = true;
        var failure = await SubscribeAsync();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, failure.StatusCode);
        Assert.IsFalse((await failure.Content.ReadAsStringAsync()).Contains("private details"));
        _stub.Refuse = false;
        (await SubscribeAsync()).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _stub.CustomerWrites);
        Assert.AreEqual(2, _stub.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnreadableSuccessDoesNotBecomeAnEmptyCatalog()
    {
        await LoginAsync();
        _stub.Malformed = true;
        var result = await _client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.BadGateway, result.StatusCode);
        Assert.IsFalse((await result.Content.ReadAsStringAsync()).Contains("private details"));
    }
}

internal sealed class BillingStub : HttpMessageHandler
{
    public int Calls;
    public int CustomerWrites;
    public int SubscriptionWrites;
    public string? PauseAt;
    public string? DropAfterCommit;
    public string State = "active";
    public bool Refuse;
    public bool Unavailable;
    public bool Malformed;
    public int FullPages;
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _reference;
    private bool _subscribed;

    private static object Product(string handle, string family = "test-offers", bool archived = false, bool card = false)
        => new
        {
            handle, name = "Monthly", price_in_cents = 2500, interval = 1, interval_unit = "month",
            product_family = new { handle = family }, require_credit_card = card,
            archived_at = archived ? "2023-01-01T00:00:00Z" : null
        };

    private object Customer => new { id = 71, reference = _reference };
    private object Subscription => new
    {
        subscription = new
        {
            id = 85, customer = Customer, product = Product("monthly"), product_price_in_cents = 2100,
            currency = "EUR", state = State, next_assessment_at = "2030-07-15T01:00:00Z"
        }
    };

    private static HttpResponseMessage Json(object data, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(data) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        var uri = request.RequestUri!;
        Assert.AreEqual("billing.invalid", uri.Host);
        Assert.AreEqual("Basic", request.Headers.Authorization!.Scheme);
        Assert.AreEqual("stub-only:x", Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization.Parameter!)));
        var query = QueryHelpers.ParseQuery(uri.Query);
        switch (uri.AbsolutePath)
        {
            case "/test-site/products.json":
                if (Malformed) return Json(new[] { new { message = "private details" } });
                if (int.Parse(query["page"].Single()!) <= FullPages)
                    return Json(Enumerable.Repeat(new { product = Product("outside", "another") }, 200));
                return Json(new[] { Product("monthly"), Product("archived", archived: true),
                    Product("outside", "another"), Product("card", card: true) }.Select(product => new { product }));
            case "/test-site/customers/lookup.json":
                return _reference == query["reference"].Single()
                    ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
            case "/test-site/customers/71/subscriptions.json":
                return Json(_subscribed ? new[] { Subscription } : Array.Empty<object>());
        }

        Assert.AreEqual(HttpMethod.Post, request.Method);
        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        var operation = uri.AbsolutePath switch
        {
            "/test-site/customers.json" => "customer",
            "/test-site/subscriptions.json" => "subscription",
            _ => throw new AssertFailedException("Unexpected SDK operation")
        };
        if (operation == PauseAt)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(ct);
        }
        var item = body.GetProperty(operation);
        if (operation == "customer")
        {
            Interlocked.Increment(ref CustomerWrites);
            _reference = item.GetProperty("reference").GetString();
            Assert.IsTrue(Guid.TryParse(_reference, out _));
            Assert.AreEqual("demouser@microsoft.com", item.GetProperty("email").GetString());
        }
        else
        {
            Interlocked.Increment(ref SubscriptionWrites);
            Assert.AreEqual(71, item.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("monthly", item.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", item.GetProperty("payment_collection_method").GetString());
            if (Unavailable) return Json(new { }, HttpStatusCode.ServiceUnavailable);
            if (Refuse) return Json(new { errors = new[] { "private details" } }, HttpStatusCode.UnprocessableEntity);
            _subscribed = true;
        }
        if (operation == DropAfterCommit) throw new HttpRequestException("Connection lost after commit");
        return operation == "customer" ? Json(new { customer = Customer }) : Json(Subscription);
    }
}
