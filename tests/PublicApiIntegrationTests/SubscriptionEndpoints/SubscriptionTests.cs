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
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingStub _provider = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void SetUp()
    {
        _host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                var options = new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
                services.AddScoped(_ => new CatalogContext(options));
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _provider);
            }));
        _client = _host.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    [TestCleanup]
    public void TearDown()
    {
        _client.Dispose();
        _host.Dispose();
    }

    private async Task Login(string name = "demouser")
    {
        var response = await _client.PostAsJsonAsync("api/authenticate", new
        {
            username = name + "@microsoft.com", password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var auth = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> Subscribe(string handle = "monthly") =>
        _client.PostAsJsonAsync("api/subscriptions", new { planHandle = handle });

    [TestMethod]
    public async Task RequiresBearerOnEveryEndpoint()
    {
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.Calls);
    }

    [TestMethod]
    public async Task OnlyOffersEligiblePlansAndRejectsIdentityOverridesBeforeWriting()
    {
        await Login();
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(1234, plans[0].GetProperty("priceInCents").GetInt32());
        foreach (var handle in new[] { "", "other-family", "archived", "card", "not-found" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync("api/subscriptions", new { planHandle = "monthly", customerId = 17 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ConfirmsContractPriceAndReadsLiveStateForTheTokenOwnerOnly()
    {
        await Login();
        var result = await Subscribe();
        Assert.AreEqual(HttpStatusCode.Created, result.StatusCode);
        var confirmation = (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual(998, confirmation.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("active", confirmation.GetProperty("state").GetString());
        Assert.AreEqual(2028, confirmation.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.AreEqual("demouser@microsoft.com", _provider.CustomerEmail);
        Assert.AreEqual("remittance", _provider.CollectionMethod);
        Assert.AreEqual(17, _provider.EnrolledCustomer);
        Assert.AreEqual("monthly", _provider.EnrolledPlan);
        Assert.IsTrue(_provider.UsedConfiguredBaseAndAuth);
        _provider.State = "paused";
        var mine = (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");
        Assert.AreEqual("paused", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        await Login("admin");
        var other = (await _client.GetFromJsonAsync<JsonElement>("api/my-subscriptions")).GetProperty("subscriptions");
        Assert.AreEqual(0, other.GetArrayLength());
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task ConcurrentSubmitClaimsBeforeSending(string stage)
    {
        await Login();
        _provider.Block = stage;
        var first = Subscribe();
        try
        {
            await _provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        }
        finally { _provider.Resume.TrySetResult(); }
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [DataTestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task LostResponseReconcilesWithoutResending(string stage)
    {
        await Login();
        _provider.DropResponse = stage;
        var response = await Subscribe();
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(42, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription").GetProperty("id").GetInt32());
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnconfirmedWriteStaysClaimedUntilItCanBeRead()
    {
        await Login();
        _provider.DropResponse = "subscription";
        _provider.HideEnrollment = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        _provider.HideEnrollment = false;
        _provider.State = "pending";
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        _provider.State = "active";
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task EnrollmentUsesTheSamePaginatedOffersAsBrowse()
    {
        await Login();
        _provider.FullFirstPage = true;
        var plans = (await _client.GetFromJsonAsync<JsonElement>("api/subscription-plans")).GetProperty("plans");
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(2, _provider.SecondPageReads);
    }

    [TestMethod]
    public async Task RejectionReleasesClaimAndDoesNotLeakBody()
    {
        await Login();
        _provider.Reject = true;
        var rejected = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("internal-details"));
        _provider.Reject = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task UnreadableLookupIsNotAbsence()
    {
        await Login();
        _provider.CorruptCustomer = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("MaxioAdvancedBilling"));
        Assert.AreEqual(0, _provider.CustomerWrites);
    }
}

internal sealed class BillingStub : HttpMessageHandler
{
    public int Calls, CustomerWrites, SubscriptionWrites, EnrolledCustomer;
    public bool UsedConfiguredBaseAndAuth = true, Reject, CorruptCustomer, HideEnrollment, FullFirstPage;
    public int SecondPageReads;
    public string? CustomerEmail, CollectionMethod, EnrolledPlan, Block, DropResponse;
    public string State = "active";
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _customer, _subscription;

    private static object Product(string handle, string family = "test-family", bool card = false, string? archived = null) => new
    {
        product = new { handle, name = "Monthly", interval = 1, interval_unit = "month", price_in_cents = 1234,
            require_credit_card = card, archived_at = archived, product_family = new { handle = family } }
    };
    private object Customer => new { id = 17, reference = _customer };
    private object Enrollment => new
    {
        subscription = new { id = 42, reference = _subscription, state = State, customer = Customer,
            product = JsonSerializer.SerializeToElement(Product("monthly")).GetProperty("product"),
            product_price_in_cents = 998, currency = "USD", next_assessment_at = "2028-02-01T12:00:00Z" }
    };
    private static HttpResponseMessage Json(object value, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(value) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        var uri = request.RequestUri!;
        UsedConfiguredBaseAndAuth &= uri.AbsoluteUri.StartsWith("https://billing.invalid/stub/") &&
            request.Headers.Authorization?.Scheme == "Basic";
        if (request.Method == HttpMethod.Get)
        {
            if (uri.AbsolutePath.EndsWith("/products.json"))
            {
                var page = QueryHelpers.ParseQuery(uri.Query)["page"];
                if (FullFirstPage && page == "1")
                    return Json(Enumerable.Repeat(Product("ignored", "other"), 200));
                if (page == "2") Interlocked.Increment(ref SecondPageReads);
                return Json(new[] { Product("monthly"), Product("other-family", "other"), Product("card", card: true),
                    Product("archived", archived: "2026-01-10T00:00:00Z") });
            }
            if (uri.AbsolutePath.EndsWith("/customers/lookup.json"))
            {
                if (CorruptCustomer) return Json(new { customer = "invalid" });
                return _customer != null && QueryHelpers.ParseQuery(uri.Query)["reference"] == _customer
                    ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
            }
            if (uri.AbsolutePath.EndsWith("/customers/17/subscriptions.json"))
                return Json(HideEnrollment || _subscription == null ? Array.Empty<object>() : new[] { Enrollment });
            throw new InvalidOperationException("Unexpected billing read");
        }

        var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        var stage = body.EnumerateObject().Single().Name;
        var payload = body.GetProperty(stage);
        if (stage == "customer") Interlocked.Increment(ref CustomerWrites);
        else Interlocked.Increment(ref SubscriptionWrites);
        if (Block == stage)
        {
            Started.TrySetResult();
            await Resume.Task.WaitAsync(ct);
        }
        if (stage == "customer")
        {
            CustomerEmail = payload.GetProperty("email").GetString();
            _customer = payload.GetProperty("reference").GetString();
        }
        else
        {
            if (Reject) return Json(new { errors = new[] { "internal-details" } }, HttpStatusCode.UnprocessableEntity);
            EnrolledCustomer = payload.GetProperty("customer_id").GetInt32();
            EnrolledPlan = payload.GetProperty("product_handle").GetString();
            CollectionMethod = payload.GetProperty("payment_collection_method").GetString();
            _subscription = payload.GetProperty("reference").GetString();
        }
        if (DropResponse == stage) throw new HttpRequestException("Connection reset after commit");
        return Json(stage == "customer" ? new { customer = Customer } : Enrollment, HttpStatusCode.Created);
    }
}
