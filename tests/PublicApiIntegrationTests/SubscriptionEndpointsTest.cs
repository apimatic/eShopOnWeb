using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly BillingTestApplication _app = new();
    private BillingHandler Site => _app.Handler;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Setup()
    {
        _client = _app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        _client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetNormalUserToken());
    }

    [TestCleanup]
    public void Cleanup()
    {
        _app.Dispose();
        Assert.IsNull(Site.Failure, Site.Failure?.ToString());
    }

    private Task<HttpResponseMessage> Subscribe(string handle = "standard") => _client.PostAsJsonAsync("api/subscriptions",
        new { productHandle = handle, customerId = 999, userId = "another-user", email = "not-the-shopper@example.org" });

    [TestMethod]
    public async Task BearerRequiredOnEveryRoute()
    {
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, Site.ProductReads);
    }

    [TestMethod]
    public async Task OffersOnlyCurrentFamilyIncludingLaterPages()
    {
        Site.SecondPage = true;
        var result = await _client.GetFromJsonAsync<PlanListResponse>("api/subscription-plans");
        Assert.AreEqual(2, Site.ProductReads);
        Assert.IsFalse(result!.IsTruncated);
        Assert.AreEqual("standard", result.Plans.Single().Handle);
        foreach (var handle in new[] { "retired", "foreign", "STANDARD", "missing" })
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, (await Subscribe(handle)).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(" ")).StatusCode);
        Assert.AreEqual(0, Site.CustomerPosts);
        Assert.AreEqual(0, Site.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentRequestsReplayOneEnrollmentAndAccountReadsFreshState()
    {
        Site.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Subscribe();
        await Site.Dispatch.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Site.Hold.SetResult();
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        var replay = await Subscribe();
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var enrollment = await replay.Content.ReadFromJsonAsync<Enrollment>();
        Assert.AreEqual(42, enrollment!.Subscription.Id);
        Assert.AreEqual(1732L, enrollment.Subscription.Plan.PriceInCents);
        Assert.AreEqual(3, enrollment.Subscription.Plan.Interval);
        Assert.AreEqual(TimeSpan.FromHours(4), enrollment.Subscription.NextBillingDate!.Value.Offset);
        Assert.AreEqual(1, Site.CustomerPosts);
        Assert.AreEqual(1, Site.SubscriptionPosts);
        Site.State = "new_provider_state";
        var account = await _client.GetFromJsonAsync<SubscriptionListResponse>("api/my-subscriptions");
        Assert.AreEqual(Site.State, account!.Subscriptions.Single().State);
        Site.WrongOwner = true;
        account = await _client.GetFromJsonAsync<SubscriptionListResponse>("api/my-subscriptions");
        Assert.IsTrue(account!.IsIncomplete);
        Assert.AreEqual(0, account.Subscriptions.Count);
        Assert.AreEqual(HttpStatusCode.BadGateway, (await Subscribe()).StatusCode);
        _client.DefaultRequestHeaders.Authorization = new("Bearer", ApiTokenHelper.GetAdminUserToken());
        account = await _client.GetFromJsonAsync<SubscriptionListResponse>("api/my-subscriptions");
        Assert.AreEqual(0, account!.Subscriptions.Count);
        Assert.IsFalse(account.IsIncomplete);
    }

    [TestMethod]
    [DataRow("customer")]
    [DataRow("subscription")]
    public async Task LostWriteResponseIsReconciledWithoutResending(string write)
    {
        Site.DropResponse = write;
        var response = await Subscribe();
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(42, (await response.Content.ReadFromJsonAsync<Enrollment>())!.Subscription.Id);
        Assert.AreNotEqual(Site.CustomerRef, Site.SubscriptionRef);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claims = await db.Set<BillingClaim>().ToListAsync();
        Assert.AreEqual(2, claims.Count);
        Assert.IsTrue(claims.All(c => c.Phase == ClaimPhase.Confirmed));
        db.RemoveRange(claims);
        await db.SaveChangesAsync();
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, Site.CustomerPosts);
        Assert.AreEqual(1, Site.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DelayedVisibilityKeepsClaimUntilWorkerConfirms()
    {
        Site.Hidden = true;
        Site.DropResponse = "subscription";
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, (await Subscribe()).StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var claim = await db.Set<BillingClaim>().SingleAsync(c => c.ProductHandle != null);
        claim.CheckAfter = DateTimeOffset.UtcNow.AddSeconds(-1);
        await db.SaveChangesAsync();
        Site.Hidden = false;
        await scope.ServiceProvider.GetRequiredService<IBillingReconciler>().RunAsync(default);
        await db.Entry(claim).ReloadAsync();
        Assert.AreEqual(ClaimPhase.Confirmed, claim.Phase);
        Assert.AreEqual(42, claim.ProviderId);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, Site.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RepeatedProviderPageDoesNotAuthorizeAWritingRequest()
    {
        Site.RepeatPage = true;
        var result = await _client.GetFromJsonAsync<PlanListResponse>("api/subscription-plans");
        Assert.IsTrue(result!.IsTruncated);
        Assert.AreEqual(2, Site.ProductReads);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe()).StatusCode);
        Assert.AreEqual(0, Site.CustomerPosts);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task MalformedSuccessOrUnavailableAfterWriteDoesNotCauseRetry(bool malformed)
    {
        Site.UnreadableWrite = malformed;
        Site.Unavailable = !malformed;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, Site.SubscriptionPosts);
    }

    [TestMethod]
    public async Task DuplicateClaimInsertIsRejectedEvenInMemory()
    {
        using var scope = _app.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<BillingClaimStore>();
        var refs = scope.ServiceProvider.GetRequiredService<BillingReferences>();
        BillingClaim Claim() => new() { Destination = refs.Destination, Reference = BillingReferences.Customer("unique"), UserId = "unique" };
        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => store.TryClaimAsync(Claim(), default))));
        Assert.AreEqual(1, claims.Count(success => success));
    }

    [TestMethod]
    public async Task RejectionReleasesOnlyEnrollmentAndErrorsAreSanitized()
    {
        Site.Malformed = true;
        var invalid = await Subscribe();
        Assert.AreEqual(HttpStatusCode.BadGateway, invalid.StatusCode);
        Assert.IsFalse((await invalid.Content.ReadAsStringAsync()).Contains("private-data"));
        Site.Malformed = false;
        Site.RejectSignup = true;
        var refusal = await Subscribe();
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refusal.StatusCode);
        Assert.IsFalse((await refusal.Content.ReadAsStringAsync()).Contains("private-data"));
        Site.RejectSignup = false;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, Site.CustomerPosts);
        Assert.AreEqual(2, Site.SubscriptionPosts);
    }
}
