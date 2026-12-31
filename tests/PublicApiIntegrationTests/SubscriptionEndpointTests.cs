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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointTests
{
    private readonly BillingHandler _provider = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public async Task Initialize()
    {
        _host = ProgramTest.CreateApplication(_provider);
        _client = _host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await Login("demouser@microsoft.com");
    }

    [TestCleanup]
    public void DisposeHost()
    {
        _client?.Dispose();
        _host?.Dispose();
    }

    private async Task Login(string username)
    {
        var response = await _client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var login = await response.Content.ReadFromJsonAsync<JsonElement>();
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            login.GetProperty("token").GetString());
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "monthly") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    [TestMethod]
    public async Task RequiresBearerEvenWithLoginCookie()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _provider.ProductReads);
    }

    [TestMethod]
    public async Task OnlyOfferedProductsCanBePurchased()
    {
        var result = await _client.GetFromJsonAsync<JsonElement>("/api/subscription-plans");
        Assert.AreEqual("monthly", result.GetProperty("plans").EnumerateArray().Single().GetProperty("handle").GetString());
        foreach (var handle in new[] { "", " ", "MONTHLY", "foreign", "archived", "card", "unknown" })
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "monthly", customerId = 9 });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _provider.CustomerWrites);
        Assert.AreEqual(0, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task ReconcilesBothLostResponsesAndReadsLiveStateWithoutLocalRows()
    {
        _provider.DropResponses = true;
        var first = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        var details = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual(41, details.GetProperty("id").GetInt32());
        Assert.AreEqual(3456, details.GetProperty("plan").GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("active", details.GetProperty("state").GetString());
        Assert.AreEqual(2031, details.GetProperty("nextBillingDate").GetDateTimeOffset().Year);

        using var scope = _host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        Assert.AreEqual(2, await db.BillingClaims.CountAsync(c => c.ProviderId != null));
        db.BillingClaims.RemoveRange(db.BillingClaims);
        await db.SaveChangesAsync();

        _provider.State = "paused";
        var account = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual("paused", account.GetProperty("subscriptions")[0].GetProperty("state").GetString());
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
        await Login("admin@microsoft.com");
        account = await _client.GetFromJsonAsync<JsonElement>("/api/my-subscriptions");
        Assert.AreEqual(0, account.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task OverlappingCreatesAreClaimedBeforeSending()
    {
        _provider.PauseWrites = true;
        var first = Subscribe();
        await _provider.CustomerStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        _provider.AllowCustomer.SetResult();
        await _provider.SubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        _provider.AllowSubscription.SetResult();
        Assert.AreEqual(HttpStatusCode.OK, (await first).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(1, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RefusalReleasesClaimAndUncertainWriteCannotBeResent()
    {
        _provider.Reject = true;
        var response = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private"));
        _provider.Reject = false;
        _provider.DropResponses = true;
        _provider.HideEnrollment = true;
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await Subscribe()).StatusCode);
        _provider.HideEnrollment = false;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _provider.CustomerWrites);
        Assert.AreEqual(2, _provider.SubscriptionWrites);
    }

    [TestMethod]
    public async Task RetriesTransientReadAndRejectsMalformedCatalog()
    {
        _provider.BadCatalog = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        Assert.AreEqual(2, _provider.ProductReads);
        Assert.AreEqual(0, _provider.CustomerWrites);
    }

    private sealed class BillingHandler : HttpMessageHandler
    {
        public int ProductReads, CustomerWrites, SubscriptionWrites;
        public bool DropResponses, PauseWrites, Reject, HideEnrollment, BadCatalog;
        public string State = "active";
        public readonly TaskCompletionSource CustomerStarted = new(), AllowCustomer = new(),
            SubscriptionStarted = new(), AllowSubscription = new();
        private string? _customer, _enrollment;

        private static object Plan(string handle, string family = "membership", bool card = false, string? archived = null)
            => new { handle, name = "Monthly", price_in_cents = 3456, interval = 1, interval_unit = "month",
                product_family = new { handle = family }, require_credit_card = card, archived_at = archived };

        private object Customer => new { id = 31, reference = _customer };
        private object Enrollment => new { subscription = new { id = 41, customer = Customer, product = Plan("monthly"),
            state = State, reference = _enrollment, currency = "USD", next_assessment_at = "2031-05-01T00:00:00Z" } };

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-only:x")),
                request.Headers.Authorization?.ToString());
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.invalid", uri.Host);
            var query = QueryHelpers.ParseQuery(uri.Query);
            switch (request.Method + " " + uri.AbsolutePath)
            {
                case "GET /gateway/products.json":
                    Interlocked.Increment(ref ProductReads);
                    if (BadCatalog)
                        return ProductReads == 1 ? Json(new { }, HttpStatusCode.ServiceUnavailable) : Json(new[] { new { } });
                    if (query["page"] == "1")
                        return Json(Enumerable.Repeat(new { product = Plan("foreign", "other") }, 200));
                    return Json(new[] { new { product = Plan("monthly") }, new { product = Plan("card", card: true) },
                        new { product = Plan("archived", archived: "2025-01-01T00:00:00Z") } });
                case "GET /gateway/customers/lookup.json":
                    return _customer != null && query["reference"] == _customer
                        ? Json(new { customer = Customer }) : Json(new { }, HttpStatusCode.NotFound);
                case "POST /gateway/customers.json":
                    Interlocked.Increment(ref CustomerWrites);
                    CustomerStarted.TrySetResult();
                    if (PauseWrites) await AllowCustomer.Task.WaitAsync(ct);
                    var customer = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("customer");
                    Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                    _customer = customer.GetProperty("reference").GetString();
                    if (DropResponses) throw new HttpRequestException("Lost customer response");
                    return Json(new { customer = Customer });
                case "GET /gateway/customers/31/subscriptions.json":
                    return Json(_enrollment == null || HideEnrollment ? Array.Empty<object>() : new[] { Enrollment });
                case "POST /gateway/subscriptions.json":
                    Interlocked.Increment(ref SubscriptionWrites);
                    SubscriptionStarted.TrySetResult();
                    if (PauseWrites) await AllowSubscription.Task.WaitAsync(ct);
                    var body = (await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("subscription");
                    Assert.AreEqual(31, body.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("monthly", body.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                    if (Reject) return Json(new { errors = new[] { "private" } }, HttpStatusCode.UnprocessableEntity);
                    _enrollment = body.GetProperty("reference").GetString();
                    if (DropResponses) throw new HttpRequestException("Lost subscription response");
                    return Json(Enrollment);
                default:
                    throw new InvalidOperationException("Unexpected SDK route");
            }
        }
    }
}
