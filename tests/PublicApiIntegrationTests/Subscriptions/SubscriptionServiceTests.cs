using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Subscriptions;

[TestClass]
public class SubscriptionServiceTests
{
    private const string PlansJson = """[{"product":{"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}}]""";
    private const string CustomerJson = """{"customer":{"id":100409603,"reference":"user-1","email":"user@example.com"}}""";
    private const string SubscriptionJson = """{"subscription":{"id":95819239,"state":"active","product_price_in_cents":29900,"current_period_ends_at":"2027-01-21T07:16:30+05:00","reference":"sub:user-1:eshop-pro","product":{"handle":"eshop-pro","name":"Pro Plan"}}}""";
    private const string SubscriptionListJson = "[" + SubscriptionJson + "]";

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string?> Bodies { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? null : request.Content.ReadAsStringAsync().Result);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static MaxioAdvancedBillingClient Client(StubHandler handler)
    {
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",             // placeholder, never a real credential
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };
        var options = new MaxioAdvancedBillingClientOptions();
        MaxioRegistration.ConfigureOptions(settings, options);
        return new MaxioAdvancedBillingClient(new HttpClient(handler), options);
    }

    private static (SubscriptionService Service, CatalogContext Db) Service(StubHandler handler)
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            Subdomain = "test-site",
            ProductFamilyHandle = "test-family"
        };
        var service = new SubscriptionService(Client(handler), db, Options.Create(settings),
            NullLogger<SubscriptionService>.Instance);
        return (service, db);
    }

    private static bool IsPost(HttpRequestMessage r, string suffix) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith(suffix);

    private static bool IsGet(HttpRequestMessage r, string segment) =>
        r.Method == HttpMethod.Get && r.RequestUri!.AbsolutePath.Contains(segment);

    private static readonly SubscriptionUser User = new("user-1", "user@example.com");

    [TestMethod]
    public async Task ListsPlansFromProductEnvelope()
    {
        var handler = new StubHandler(r => IsGet(r, "products") ? Json(HttpStatusCode.OK, PlansJson) : Json(HttpStatusCode.NotFound, "{}"));
        var (service, _) = Service(handler);

        var result = await service.ListPlansAsync(CancellationToken.None);

        Assert.AreEqual(1, result.Plans.Count);
        Assert.AreEqual("eshop-pro", result.Plans[0].Handle);
        Assert.AreEqual(29900L, result.Plans[0].PriceInCents);
        Assert.IsFalse(result.Truncated);
    }

    [TestMethod]
    public async Task SubscribeIsIdempotentAndSendsEachWriteOnce()
    {
        var handler = new StubHandler(r =>
        {
            if (IsGet(r, "products")) return Json(HttpStatusCode.OK, PlansJson);
            if (IsGet(r, "/customers/lookup")) return Json(HttpStatusCode.NotFound, "{}");
            if (IsPost(r, "/customers.json")) return Json(HttpStatusCode.Created, CustomerJson);
            if (IsPost(r, "/subscriptions.json")) return Json(HttpStatusCode.Created, SubscriptionJson);
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var (service, _) = Service(handler);

        var first = await service.SubscribeAsync(User, "eshop-pro", Guid.NewGuid(), CancellationToken.None);
        var second = await service.SubscribeAsync(User, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual("active", second.State);
        Assert.AreEqual(100409603, second.MaxioCustomerId);
        Assert.IsTrue(handler.Requests.Count(r => IsPost(r, "/customers.json")) == 1);
        Assert.IsTrue(handler.Requests.Count(r => IsPost(r, "/subscriptions.json")) == 1);
    }

    [TestMethod]
    public async Task CustomerConnectionDropIsSettledByReference()
    {
        var lookups = 0;
        var handler = new StubHandler(r =>
        {
            if (IsGet(r, "products")) return Json(HttpStatusCode.OK, PlansJson);
            if (IsGet(r, "/customers/lookup")) return Json(++lookups == 1 ? HttpStatusCode.NotFound : HttpStatusCode.OK, CustomerJson);
            if (IsPost(r, "/customers.json")) throw new HttpRequestException("connection reset");
            if (IsPost(r, "/subscriptions.json")) return Json(HttpStatusCode.Created, SubscriptionJson);
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var (service, _) = Service(handler);

        var result = await service.SubscribeAsync(User, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(95819239, result.Id);
        Assert.AreEqual(1, handler.Requests.Count(r => IsPost(r, "/customers.json")));
    }

    [TestMethod]
    public async Task SubscriptionConnectionDropIsSettledByReference()
    {
        var handler = new StubHandler(r =>
        {
            if (IsGet(r, "products")) return Json(HttpStatusCode.OK, PlansJson);
            if (IsGet(r, "/customers/lookup")) return Json(HttpStatusCode.OK, CustomerJson);
            if (IsPost(r, "/subscriptions.json")) throw new HttpRequestException("connection reset");
            if (IsGet(r, "/subscriptions/lookup")) return Json(HttpStatusCode.OK, SubscriptionJson);
            return Json(HttpStatusCode.NotFound, "{}");
        });
        var (service, _) = Service(handler);

        var result = await service.SubscribeAsync(User, "eshop-pro", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(95819239, result.Id);
        Assert.AreEqual("eshop-pro", result.PlanHandle);
        Assert.AreEqual(1, handler.Requests.Count(r => IsPost(r, "/subscriptions.json")));
    }

    [TestMethod]
    public async Task MySubscriptionsReturnsOnlyTheCallersRecords()
    {
        var handler = new StubHandler(r => IsGet(r, "/subscriptions.json")
            ? Json(HttpStatusCode.OK, SubscriptionListJson)
            : Json(HttpStatusCode.NotFound, "{}"));
        var (service, db) = Service(handler);

        db.SubscriptionClaims.AddRange(
            new SubscriptionClaim
            {
                Id = "sub:user-1:eshop-pro", UserKey = "user-1", PlanHandle = "eshop-pro",
                CustomerReference = "user-1", SubscriptionReference = "sub:user-1:eshop-pro",
                MaxioCustomerId = 100409603, MaxioSubscriptionId = 95819239,
                Status = SubscriptionClaimStatus.Active, CreatedAtUtc = DateTimeOffset.UtcNow
            },
            new SubscriptionClaim
            {
                Id = "sub:user-2:eshop-pro", UserKey = "user-2", PlanHandle = "eshop-pro",
                CustomerReference = "user-2", SubscriptionReference = "sub:user-2:eshop-pro",
                MaxioCustomerId = 999, MaxioSubscriptionId = 111,
                Status = SubscriptionClaimStatus.Active, CreatedAtUtc = DateTimeOffset.UtcNow
            });
        await db.SaveChangesAsync();

        var mine = await service.ListMineAsync("user-1", Guid.NewGuid(), CancellationToken.None);

        Assert.AreEqual(1, mine.Count);
        Assert.AreEqual(95819239, mine[0].Id);
        Assert.AreEqual("active", mine[0].State);
        Assert.IsFalse(mine[0].Stale);
    }

    [TestMethod]
    public void BlankRequiredSettingsFailFast()
    {
        var settings = new MaxioSettings { ApiKey = " ", Subdomain = "site", ProductFamilyHandle = "family" };
        var ex = Assert.ThrowsException<InvalidOperationException>(() => settings.ValidateOrThrow());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
        Assert.IsFalse(ex.Message.Contains("test-key"));
    }
}
