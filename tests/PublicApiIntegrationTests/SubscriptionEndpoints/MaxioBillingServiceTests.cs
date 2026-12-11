using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioBillingServiceTests
{
    private const string User = "shopper@example.test";

    /// <summary>The HttpClient seam: a stub that plays Maxio and records every request.</summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = new();
        public Func<HttpRequestMessage, HttpResponseMessage>? OnCreateSubscription { get; set; }
        public Func<HttpRequestMessage, HttpResponseMessage>? OnFind { get; set; }

        private const string Product = "{\"product\":{\"handle\":\"plan-a\",\"name\":\"Plan A\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}";
        private const string Sub = "{\"subscription\":{\"id\":10,\"state\":\"active\",\"product_price_in_cents\":2900,\"next_assessment_at\":\"2027-01-01T00:00:00Z\",\"product\":{\"handle\":\"plan-a\",\"name\":\"Plan A\"}}}";

        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var path = r.RequestUri!.AbsolutePath;
            Calls.Add($"{r.Method} {path}");
            if (path.Contains("/product_families/")) return Task.FromResult(Json(HttpStatusCode.OK, "[" + Product + "]"));
            if (path.Contains("/customers/lookup")) return Task.FromResult(Json(HttpStatusCode.OK, "{\"customer\":{\"id\":1,\"reference\":\"" + User + "\"}}"));
            if (path.EndsWith("/subscriptions.json") && r.Method == HttpMethod.Post)
                return Task.FromResult((OnCreateSubscription ?? (_ => Json(HttpStatusCode.Created, Sub)))(r));
            if (path.Contains("/subscriptions/lookup"))
                return Task.FromResult((OnFind ?? (_ => Json(HttpStatusCode.NotFound, "{}")))(r));
            if (path.Contains("/subscriptions/10")) return Task.FromResult(Json(HttpStatusCode.OK, Sub));
            return Task.FromResult(Json(HttpStatusCode.NotFound, "{}"));
        }

        public int CreateCalls => Calls.Count(c => c.StartsWith("POST") && c.EndsWith("/subscriptions.json"));
    }

    private static (MaxioBillingService Svc, StubHandler Stub, CatalogContext Db) Build(string? dbName = null)
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(dbName ?? Guid.NewGuid().ToString()).Options);
        var stub = new StubHandler();
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "k", Password = "x" },
            Retry = RetryOptions.Disabled(),
        };
        options.Server.Production.Us.Site = "test-site";
        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, options);
        var settings = Options.Create(new MaxioSettings { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "fam" });
        // The customer already exists in these tests, so UserManager is never touched.
        var identityDb = new AppIdentityDbContext(new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var users = new UserManager<ApplicationUser>(new Microsoft.AspNetCore.Identity.EntityFrameworkCore.UserStore<ApplicationUser>(identityDb), null!, null!, null!, null!, null!, null!, null!, null!);
        return (new MaxioBillingService(client, db, users, settings, NullLogger<MaxioBillingService>.Instance), stub, db);
    }

    [TestMethod]
    public async Task Subscribe_CreatesOnce_AndRepeatReturnsExisting()
    {
        var dbName = Guid.NewGuid().ToString();
        var (svc, stub, db) = Build(dbName);
        var (svc2, stub2, _) = Build(dbName); // a second request: its own scoped DbContext over the same store

        var first = await svc.SubscribeAsync(User, "plan-a", default);
        var second = await svc2.SubscribeAsync(User, "plan-a", default);

        Assert.IsTrue(first.Created);
        Assert.IsFalse(second.Created);
        Assert.AreEqual("active", first.Subscription.State);
        Assert.AreEqual(1, stub.CreateCalls);
        Assert.AreEqual(0, stub2.CreateCalls);
        Assert.AreEqual(1, await db.MaxioSubscriptionLinks.CountAsync());
    }

    [TestMethod]
    public async Task Subscribe_RejectsPlanNotInCatalog_WithoutWriting()
    {
        var (svc, stub, db) = Build();

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync(User, "not-offered", default));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        Assert.AreEqual(0, stub.CreateCalls);
        Assert.AreEqual(0, await db.MaxioSubscriptionLinks.CountAsync());
    }

    [TestMethod]
    public async Task Subscribe_ConnectionFailureAfterSend_ReReadsAndAdoptsWithoutResending()
    {
        var (svc, stub, _) = Build();
        stub.OnCreateSubscription = _ => throw new HttpRequestException("connection reset");
        stub.OnFind = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"subscription\":{\"id\":10,\"state\":\"active\",\"product\":{\"handle\":\"plan-a\"}}}", Encoding.UTF8, "application/json"),
        };

        var result = await svc.SubscribeAsync(User, "plan-a", default);

        Assert.IsTrue(result.Created);
        Assert.AreEqual(10, result.Subscription.MaxioSubscriptionId);
        Assert.AreEqual(1, stub.CreateCalls);
    }

    [TestMethod]
    public async Task Subscribe_ConnectionFailureAndNothingFound_ReleasesClaim()
    {
        var (svc, stub, db) = Build();
        stub.OnCreateSubscription = _ => throw new HttpRequestException("connection reset");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync(User, "plan-a", default));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.AreEqual(0, await db.MaxioSubscriptionLinks.CountAsync()); // claim released, a retry is possible
        Assert.AreEqual(1, stub.CreateCalls);
    }

    [TestMethod]
    public async Task Subscribe_ConnectionFailureAndReReadFails_RecordsUnknownAndKeepsClaim()
    {
        var (svc, stub, db) = Build();
        stub.OnCreateSubscription = _ => throw new HttpRequestException("connection reset");
        stub.OnFind = _ => throw new HttpRequestException("still down");

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync(User, "plan-a", default));

        Assert.AreEqual(HttpStatusCode.Accepted, ex.StatusCode);
        var row = await db.MaxioSubscriptionLinks.SingleAsync();
        Assert.AreEqual(SubscriptionLinkStatus.Unknown, row.Status);
    }

    [TestMethod]
    public async Task Subscribe_ProviderRefusal_ReleasesClaimAndSurfacesReason()
    {
        var (svc, stub, db) = Build();
        stub.OnCreateSubscription = _ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent("{\"errors\":[\"nope\"]}", Encoding.UTF8, "application/json"),
        };

        var ex = await Assert.ThrowsExceptionAsync<BillingException>(() => svc.SubscribeAsync(User, "plan-a", default));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, ex.StatusCode);
        StringAssert.Contains(ex.Message, "nope");
        Assert.AreEqual(0, await db.MaxioSubscriptionLinks.CountAsync());
    }
}
