using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

/// <summary>Drives the real SubscriptionService against the in-memory provider and a stubbed Maxio HTTP seam.</summary>
[TestClass]
public class SubscriptionServiceTests
{
    private const string User = "shopper@example.com";

    private sealed class StubMaxio : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }
        public bool SubscriptionExists { get; set; }

        private static HttpResponseMessage Json(HttpStatusCode code, string json) =>
            new(code) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Calls) Calls.Add($"{request.Method} {path}");
            await Task.Delay(100, ct); // widen the race window
            var custom = Override?.Invoke(request);
            if (custom is not null) return custom;

            const string product = """{"handle":"basic","name":"Basic","price_in_cents":2900,"interval":1,"interval_unit":"month"}""";
            if (path.Contains("/product_families/")) return Json(HttpStatusCode.OK, $$"""[{"product":{{product}}}]""");
            if (path == "/customers/lookup.json") return Json(HttpStatusCode.NotFound, "{}");
            if (path == "/customers.json") return Json(HttpStatusCode.Created, """{"customer":{"id":5,"email":"shopper@example.com"}}""");
            if (path == "/subscriptions/lookup.json")
                return SubscriptionExists ? Json(HttpStatusCode.OK, Sub()) : Json(HttpStatusCode.NotFound, "{}");
            if (path == "/subscriptions.json") { SubscriptionExists = true; return Json(HttpStatusCode.Created, Sub()); }
            if (path.StartsWith("/subscriptions/")) return Json(HttpStatusCode.OK, Sub());
            return Json(HttpStatusCode.NotFound, "{}");
        }

        private static string Sub() =>
            """{"subscription":{"id":9,"state":"active","next_assessment_at":"2030-01-01T00:00:00Z","product":{"handle":"basic","name":"Basic","price_in_cents":2900}}}""";

        public int Count(string prefix) { lock (Calls) return Calls.Count(c => c.StartsWith(prefix)); }
    }

    private static async Task<(ServiceProvider Sp, StubMaxio Stub)> BuildAsync()
    {
        var stub = new StubMaxio();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-placeholder",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = "test-family",
        }).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        var dbName = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase("c" + dbName));
        services.AddDbContext<AppIdentityDbContext>(o => o.UseInMemoryDatabase("i" + dbName));
        services.AddIdentity<ApplicationUser, IdentityRole>().AddEntityFrameworkStores<AppIdentityDbContext>();
        services.AddMaxioSubscriptions(config);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => stub);
        var sp = services.BuildServiceProvider();

        using var scope = sp.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var created = await users.CreateAsync(new ApplicationUser { UserName = User, Email = User }, "Pass@word1!");
        Assert.IsTrue(created.Succeeded);
        return (sp, stub);
    }

    private static async Task<T> InScope<T>(ServiceProvider sp, Func<ISubscriptionService, Task<T>> action)
    {
        using var scope = sp.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<ISubscriptionService>());
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubmit_CreatesOneCustomerAndOneSubscription()
    {
        var (sp, stub) = await BuildAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            InScope(sp, async s =>
            {
                try { return (Result: await s.SubscribeAsync(User, "basic", default), Error: (SubscriptionException?)null); }
                catch (SubscriptionException ex) { return (Result: null, Error: ex); }
            })));

        Assert.AreEqual(1, stub.Count("POST /customers.json"));
        Assert.AreEqual(1, stub.Count("POST /subscriptions.json"));
        Assert.AreEqual(1, results.Count(r => r.Result is { AlreadySubscribed: false }));
        // the loser either got the stored result or a 409-style conflict, never a second subscription
        Assert.IsTrue(results.Where(r => r.Result is null).All(r => r.Error!.Kind == SubscriptionFailureKind.Conflict));

        // a later repeat returns the existing subscription
        var again = await InScope(sp, s => s.SubscribeAsync(User, "basic", default));
        Assert.IsTrue(again.AlreadySubscribed);
        Assert.AreEqual(1, stub.Count("POST /subscriptions.json"));
        var mine = await InScope(sp, s => s.GetMySubscriptionsAsync(User, default));
        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual("active", mine[0].State);
    }

    [TestMethod]
    public async Task UnknownPlan_IsRejectedWithoutWritingToMaxio()
    {
        var (sp, stub) = await BuildAsync();
        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => InScope(sp, s => s.SubscribeAsync(User, "not-offered", default)));
        Assert.AreEqual(SubscriptionFailureKind.Rejected, ex.Kind);
        Assert.AreEqual(0, stub.Count("POST"));
    }

    [TestMethod]
    public async Task ConnectionFailureOnCreateSubscription_IsSettledByReReadingByReference()
    {
        var (sp, stub) = await BuildAsync();
        stub.Override = req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/subscriptions.json")
            {
                stub.SubscriptionExists = true; // the write landed, but the response is lost
                throw new HttpRequestException("connection reset");
            }
            return null;
        };

        var result = await InScope(sp, s => s.SubscribeAsync(User, "basic", default));

        Assert.IsFalse(result.AlreadySubscribed is false && result.Subscription.MaxioSubscriptionId is null);
        Assert.AreEqual(9, result.Subscription.MaxioSubscriptionId);
        Assert.AreEqual(1, stub.Count("POST /subscriptions.json"), "a write is never resent");
        Assert.AreEqual(1, stub.Count("GET /subscriptions/lookup.json"));
    }

    [TestMethod]
    public async Task ConnectionFailureWithNothingFound_RecordsUnknownAndNeverClaimsAsFailure()
    {
        var (sp, stub) = await BuildAsync();
        stub.Override = req =>
            req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/subscriptions.json"
                ? throw new HttpRequestException("connection reset") : null;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => InScope(sp, s => s.SubscribeAsync(User, "basic", default)));
        Assert.AreEqual(SubscriptionFailureKind.Unavailable, ex.Kind);

        using var scope = sp.CreateScope();
        var row = await scope.ServiceProvider.GetRequiredService<CatalogContext>().SubscriptionEnrollments.SingleAsync();
        Assert.AreEqual(EnrollmentStatus.Unknown, row.Status);
        Assert.AreEqual(1, stub.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task MaxioRefusal_ReleasesTheClaim()
    {
        var (sp, stub) = await BuildAsync();
        stub.Override = req =>
            req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/subscriptions.json"
                ? new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
                { Content = new StringContent("""{"errors":["nope"]}""", System.Text.Encoding.UTF8, "application/json") }
                : null;

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionException>(() => InScope(sp, s => s.SubscribeAsync(User, "basic", default)));
        Assert.AreEqual(SubscriptionFailureKind.Rejected, ex.Kind);
        StringAssert.Contains(ex.Message, "nope");

        using var scope = sp.CreateScope();
        Assert.AreEqual(0, await scope.ServiceProvider.GetRequiredService<CatalogContext>().SubscriptionEnrollments.CountAsync());
    }
}
