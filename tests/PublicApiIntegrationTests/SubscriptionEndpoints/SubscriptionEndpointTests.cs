using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Integration tests for the Maxio subscription-billing endpoints (GET /api/subscription-plans,
/// POST /api/subscriptions, GET /api/my-subscriptions) against a stubbed Maxio transport.
/// Tokens come from the real /api/authenticate endpoint (the test-minted-token path does not
/// validate in this environment — a pre-existing condition these tests deliberately avoid).
/// </summary>
[TestClass]
public class SubscriptionEndpointTests
{
    private const string Demouser = "demouser@microsoft.com";

    private const string ProHandle = "eshop-pro";

    private StubbedMaxioApiFactory _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public async Task InitAsync()
    {
        _factory = new StubbedMaxioApiFactory(new StubMaxioHandler());
        _client = _factory.CreateClient();

        // The app has UseHttpsRedirection; an http base address makes it 307-redirect to https,
        // and the Authorization header does not survive that cross-origin hop — every [Authorize]
        // endpoint would see an anonymous request. Talk https directly (TestServer is scheme-agnostic).
        _client.BaseAddress = new Uri("https://localhost");

        // The in-memory store may be shared across hosts in one test process — start from clean claim rows.
        await ClearClaimsAsync();

        var token = await AuthenticateAsync(Demouser);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _factory.Dispose();
    }

    /// <summary>
    /// UNKNOWN OUTCOMES (customer write): the enrollment POST's underlying customer create fails on
    /// the connection after the provider may have acted. The catch settles the outcome by re-reading
    /// with the reference — found, the claim is recorded Done and the flow succeeds; exactly one
    /// customer POST reaches the provider (POST is never resent by the SDK on a transport failure).
    /// </summary>
    [TestMethod]
    public async Task SubscribeReconcilesAmbiguousCustomerCreate()
    {
        var userId = await GetDemouserIdAsync();
        var customerLookupCalls = 0;

        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "list-family-products" => Json(HttpStatusCode.OK, ProductsJson),
            "read-customer-by-ref" => ++customerLookupCalls == 1
                ? NotFound() // No customer yet — proceed to create.
                : Json(HttpStatusCode.OK, CustomerJson(42, userId)), // Reconciliation re-read finds it.
            "create-customer" => throw new HttpRequestException("Simulated connection failure after the provider may have acted."),
            "create-subscription" => Json(HttpStatusCode.Created, SubscriptionJson(99, $"{userId}:{ProHandle}")),
            _ => throw Unexpected(kind)
        };

        var response = await _client.PostAsync("api/subscriptions", SubscribeBody(ProHandle));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.AreEqual(99, model!.Subscription!.Id);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(ProHandle, model.Subscription.ProductHandle);

        // The write reached the provider exactly once; the reconciliation re-read happened (404 then 200).
        Assert.AreEqual(1, Count("create-customer"));
        Assert.AreEqual(2, Count("read-customer-by-ref"));

        // Claims recorded Done with the reconciled provider ids.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var link = await db.MaxioCustomerLinks.SingleAsync(l => l.UserId == userId);
            Assert.AreEqual(MaxioClaimState.Done, link.State);
            Assert.AreEqual(42, link.MaxioCustomerId);

            var claim = await db.MaxioSubscriptionClaims.SingleAsync(c => c.ClaimKey == $"{userId}:{ProHandle}");
            Assert.AreEqual(MaxioClaimState.Done, claim.State);
            Assert.AreEqual(99, claim.SubscriptionId);
        }
    }

    /// <summary>
    /// UNKNOWN OUTCOMES (subscription write): the enrollment POST fails on the connection after the
    /// provider may have acted. The catch settles it by re-reading with the deterministic reference
    /// (FindSubscription) — found, the claim is recorded Done and the endpoint returns success with
    /// exactly one subscription created.
    /// </summary>
    [TestMethod]
    public async Task SubscribeReconcilesAmbiguousSubscriptionCreate()
    {
        var userId = await GetDemouserIdAsync();

        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "list-family-products" => Json(HttpStatusCode.OK, ProductsJson),
            "read-customer-by-ref" => NotFound(), // No customer yet.
            "create-customer" => Json(HttpStatusCode.Created, CustomerJson(42, userId)),
            "create-subscription" => throw new HttpRequestException("Simulated connection failure after the provider may have acted."),
            "find-subscription" => Json(HttpStatusCode.OK, SubscriptionJson(99, $"{userId}:{ProHandle}")), // Reconciliation re-read finds it.
            _ => throw Unexpected(kind)
        };

        var response = await _client.PostAsync("api/subscriptions", SubscribeBody(ProHandle));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<SubscribeResponse>();
        Assert.AreEqual(99, model!.Subscription!.Id);

        // Exactly one enrollment attempt reached the provider; the re-read settled the outcome.
        Assert.AreEqual(1, Count("create-subscription"));
        Assert.AreEqual(1, Count("find-subscription"));
        Assert.AreEqual(1, Count("create-customer"));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            var claim = await db.MaxioSubscriptionClaims.SingleAsync(c => c.ClaimKey == $"{userId}:{ProHandle}");
            Assert.AreEqual(MaxioClaimState.Done, claim.State);
            Assert.AreEqual(99, claim.SubscriptionId);
            // The claim's reference is the value the re-read searched by.
            Assert.AreEqual($"{userId}:{ProHandle}", claim.Reference);
        }
    }

    /// <summary>
    /// DUPLICATE CLAIMS (double-click): a second subscribe for the same user+plan meets the claim
    /// store's primary-key refusal, replays the existing subscription via the reference re-read,
    /// and never reaches the provider a second time.
    /// </summary>
    [TestMethod]
    public async Task SubscribeTwiceCreatesOnlyOneSubscription()
    {
        var userId = await GetDemouserIdAsync();

        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "list-family-products" => Json(HttpStatusCode.OK, ProductsJson),
            "read-customer-by-ref" => NotFound(),
            "create-customer" => Json(HttpStatusCode.Created, CustomerJson(42, userId)),
            "create-subscription" => Json(HttpStatusCode.Created, SubscriptionJson(99, $"{userId}:{ProHandle}")),
            "find-subscription" => Json(HttpStatusCode.OK, SubscriptionJson(99, $"{userId}:{ProHandle}")), // Replay re-read.
            _ => throw Unexpected(kind)
        };

        var first = await _client.PostAsync("api/subscriptions", SubscribeBody(ProHandle));
        var firstBody = await first.Content.ReadAsStringAsync();
        var firstModel = firstBody.FromJson<SubscribeResponse>();

        var second = await _client.PostAsync("api/subscriptions", SubscribeBody(ProHandle));
        var secondBody = await second.Content.ReadAsStringAsync();
        var secondModel = secondBody.FromJson<SubscribeResponse>();

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, $"FIRST BODY: {firstBody}");
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, $"SECOND BODY: {secondBody}");
        Assert.AreEqual(99, firstModel!.Subscription!.Id);
        Assert.AreEqual(99, secondModel!.Subscription!.Id);

        // The provider saw exactly one customer and one enrollment despite the double subscribe.
        Assert.AreEqual(1, Count("create-customer"));
        Assert.AreEqual(1, Count("create-subscription"));
        // The replay settled by re-reading, not by re-enrolling.
        Assert.AreEqual(1, Count("find-subscription"));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            Assert.AreEqual(1, await db.MaxioSubscriptionClaims.CountAsync());
            Assert.AreEqual(1, await db.MaxioCustomerLinks.CountAsync());
        }
    }

    /// <summary>
    /// PAGED READS: the plan listing walks pages until a short page — the seeded family fits one
    /// page, and the response carries the complete list.
    /// </summary>
    [TestMethod]
    public async Task SubscriptionPlansListOfferedPlans()
    {
        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "list-family-products" => Json(HttpStatusCode.OK, ProductsJson),
            _ => throw Unexpected(kind)
        };

        var response = await _client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(2, model!.SubscriptionPlans.Count);
        Assert.AreEqual(ProHandle, model.SubscriptionPlans[0].Handle);
        Assert.AreEqual("Pro Plan", model.SubscriptionPlans[0].Name);
        Assert.AreEqual(29900, model.SubscriptionPlans[0].PriceInCents);
        Assert.AreEqual(1, model.SubscriptionPlans[0].Interval);
        Assert.AreEqual("months", model.SubscriptionPlans[0].IntervalUnit);
        Assert.AreEqual("basic-plan", model.SubscriptionPlans[1].Handle);
    }

    /// <summary>
    /// CROSS-OPERATION INVARIANT: a plan handle that exists nowhere in the configured family's
    /// listing is refused (404) before any claim or write — the enrollment never reaches the provider.
    /// </summary>
    [TestMethod]
    public async Task SubscribeRejectsPlanOutsideConfiguredFamily()
    {
        var userId = await GetDemouserIdAsync();

        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "list-family-products" => Json(HttpStatusCode.OK, """
                [{"product":{"id":7126957,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"months"}}]
                """),
            _ => throw Unexpected(kind)
        };

        var response = await _client.PostAsync("api/subscriptions", SubscribeBody("basic-plan"));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, Count("create-customer"));
        Assert.AreEqual(0, Count("create-subscription"));

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
            Assert.AreEqual(0, await db.MaxioSubscriptionClaims.CountAsync(c => c.ClaimKey.StartsWith(userId)));
        }
    }

    [TestMethod]
    public async Task SubscribeRequiresAuthentication()
    {
        _client.DefaultRequestHeaders.Authorization = null;

        var response = await _client.PostAsync("api/subscriptions", SubscribeBody(ProHandle));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, Count("create-customer"));
        Assert.AreEqual(0, Count("create-subscription"));
    }

    [TestMethod]
    public async Task SubscribeRejectsMissingProductHandle()
    {
        var response = await _client.PostAsync("api/subscriptions", SubscribeBody(string.Empty));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, Count("list-family-products"));
    }

    [TestMethod]
    public async Task MySubscriptionsEmptyWhenNoCustomerExists()
    {
        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "read-customer-by-ref" => NotFound(), // Never subscribed — no customer on the provider.
            _ => throw Unexpected(kind)
        };

        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(0, model!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MySubscriptionsListsCustomerSubscriptions()
    {
        var userId = await GetDemouserIdAsync();

        _factory.Stub.Responder = (_, kind) => kind switch
        {
            "read-customer-by-ref" => Json(HttpStatusCode.OK, CustomerJson(42, userId)),
            "list-customer-subscriptions" => Json(HttpStatusCode.OK, """
                [
                  {"subscription":{"id":99,"state":"active","reference":"%REF%:eshop-pro","product":{"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"months"},"product_price_in_cents":29900,"current_period_ends_at":"2027-01-22T12:00:00+00:00","customer":{"id":42}}},
                  {"subscription":{"id":100,"state":"canceled","reference":"%REF%:basic-plan","product":{"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"months"},"product_price_in_cents":2900,"customer":{"id":42}}}
                ]
                """.Replace("%REF%", userId)),
            _ => throw Unexpected(kind)
        };

        var response = await _client.GetAsync("api/my-subscriptions");
        response.EnsureSuccessStatusCode();

        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(2, model!.Subscriptions.Count);
        Assert.AreEqual(99, model.Subscriptions[0].Id);
        Assert.AreEqual("active", model.Subscriptions[0].State);
        Assert.AreEqual(ProHandle, model.Subscriptions[0].ProductHandle);
        Assert.AreEqual(29900, model.Subscriptions[0].PriceInCents);
        Assert.IsNotNull(model.Subscriptions[0].NextBillingAt);
        Assert.AreEqual(100, model.Subscriptions[1].Id);
        Assert.AreEqual("canceled", model.Subscriptions[1].State);
    }

    #region Harness helpers

    private int Count(string kind) => _factory.Stub.Kinds.FindAll(k => k == kind).Count;

    private static StringContent SubscribeBody(string productHandle) =>
        new(JsonSerializer.Serialize(new { productHandle }), Encoding.UTF8, "application/json");

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private static InvalidOperationException Unexpected(string kind) =>
        new($"Unexpected stubbed Maxio call: '{kind}'.");

    private async Task ClearClaimsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var links = await db.MaxioCustomerLinks.ToListAsync();
        if (links.Count > 0)
        {
            db.MaxioCustomerLinks.RemoveRange(links);
        }
        var claims = await db.MaxioSubscriptionClaims.ToListAsync();
        if (claims.Count > 0)
        {
            db.MaxioSubscriptionClaims.RemoveRange(claims);
        }
        await db.SaveChangesAsync();
    }

    private async Task<string> GetDemouserIdAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        var user = await db.Users.FirstAsync(u => u.UserName == Demouser);
        return user.Id;
    }

    private async Task<string> AuthenticateAsync(string username)
    {
        var response = await _client.PostAsync("api/authenticate",
            new StringContent(
                JsonSerializer.Serialize(new { username, password = AuthorizationConstants.DEFAULT_PASSWORD }),
                Encoding.UTF8,
                "application/json"));
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(token), "Authentication returned no token.");
        return token!;
    }

    private const string ProductsJson = """
        [
          {"product":{"id":7126957,"handle":"eshop-pro","name":"Pro Plan","description":"Pro monthly plan","price_in_cents":29900,"interval":1,"interval_unit":"months","require_credit_card":false}},
          {"product":{"id":7126958,"handle":"basic-plan","name":"Basic Plan","description":"Basic monthly plan","price_in_cents":2900,"interval":1,"interval_unit":"months","require_credit_card":false}}
        ]
        """;

    private static string CustomerJson(int id, string reference) =>
        """
        {"customer":{"id":%ID%,"reference":"%REF%","email":"demouser@microsoft.com","first_name":"demouser","last_name":"microsoft.com"}}
        """.Replace("%ID%", id.ToString()).Replace("%REF%", reference);

    private static string SubscriptionJson(int id, string reference) =>
        """
        {"subscription":{"id":%ID%,"state":"active","reference":"%REF%","product":{"id":7126957,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"months"},"product_price_in_cents":29900,"current_period_ends_at":"2027-01-22T12:00:00+00:00","customer":{"id":42}}}
        """.Replace("%ID%", id.ToString()).Replace("%REF%", reference);

    #endregion
}