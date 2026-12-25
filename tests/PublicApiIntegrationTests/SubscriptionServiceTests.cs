using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    private static readonly ApplicationUser User = new() { Id = "test-user", Email = "test@example.com" };
    private static readonly SubscribeRequest Request = new("plan", "Test", "User");

    private static (SubscriptionService, SubscriptionService, FakeMaxio) Setup()
    {
        var options = new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var fake = new FakeMaxio();
        SubscriptionService Service() => new(new MaxioClient(new HttpClient(fake, false), Options.Create(new MaxioOptions
        {
            ApiKey = "test-key", BaseUrl = "http://localhost:1/", ProductFamilyHandle = "family"
        })), new AppIdentityDbContext(options));
        return (Service(), Service(), fake);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var (first, second, fake) = Setup();
        var results = await Task.WhenAll(first.Subscribe(User, Request, default), second.Subscribe(User, Request, default));
        Assert.AreEqual(1, fake.CustomerCreates);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.AreEqual(42L, results[0]!.Id);
        Assert.AreEqual(results[0]!.Id, results[1]!.Id);
        Assert.AreEqual("remittance", fake.CollectionMethod);
    }

    [TestMethod]
    public async Task LostCreateResponseIsReconciledWithoutCreatingAgain()
    {
        var (first, second, fake) = Setup();
        fake.LoseCreateResponse = true;
        await Assert.ThrowsExceptionAsync<MaxioException>(() => first.Subscribe(User, Request, default));
        var result = await second.Subscribe(User, Request, default);
        Assert.AreEqual(42L, result!.Id);
        Assert.AreEqual(1, fake.SubscriptionCreates);
    }

    [TestMethod]
    public async Task UncertainCreateWithoutRemoteResultNeverRetriesTheCharge()
    {
        var (first, second, fake) = Setup();
        fake.FailBeforeCreate = true;
        await Assert.ThrowsExceptionAsync<MaxioException>(() => first.Subscribe(User, Request, default));
        Assert.IsNull(await second.Subscribe(User, Request, default));
        Assert.AreEqual(1, fake.SubscriptionCreates);
    }

    [TestMethod]
    public async Task LegacySitesUseInvoiceCollection()
    {
        var (first, _, fake) = Setup();
        fake.RelationshipInvoicing = false;
        await first.Subscribe(User, Request, default);
        Assert.AreEqual("invoice", fake.CollectionMethod);
    }

    private sealed class FakeMaxio : HttpMessageHandler
    {
        public int CustomerCreates;
        public int SubscriptionCreates;
        public bool LoseCreateResponse;
        public bool FailBeforeCreate;
        public bool RelationshipInvoicing = true;
        public string? CollectionMethod;
        private string? _customerReference;
        private string? _subscriptionReference;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/product_families.json") return Reply("[{\"product_family\":{\"id\":1,\"handle\":\"family\"}}]");
            if (path == "/site.json") return Reply(JsonSerializer.Serialize(new { site = new { currency = "USD", relationship_invoicing_enabled = RelationshipInvoicing } }));
            if (path == "/product_families/1/products.json") return Reply("[{\"product\":{\"handle\":\"plan\",\"name\":\"Plan\",\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]");
            if (path == "/customers/lookup.json") return _customerReference == null ? Reply("{}", HttpStatusCode.NotFound) : Customer();
            if (path == "/customers.json" && request.Method == HttpMethod.Post)
            {
                CustomerCreates++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                return Customer();
            }
            if (path == "/subscriptions/lookup.json") return _subscriptionReference == null ? Reply("{}", HttpStatusCode.NotFound) : Subscription();
            if (path == "/subscriptions.json" && request.Method == HttpMethod.Post)
            {
                await Task.Delay(50, cancellationToken);
                SubscriptionCreates++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var subscription = body.RootElement.GetProperty("subscription");
                CollectionMethod = subscription.GetProperty("payment_collection_method").GetString();
                if (FailBeforeCreate) throw new HttpRequestException("Simulated network failure");
                _subscriptionReference = subscription.GetProperty("reference").GetString();
                if (LoseCreateResponse) throw new HttpRequestException("Simulated lost response");
                return Subscription();
            }
            throw new InvalidOperationException($"Unexpected Maxio request: {path}");
        }

        private HttpResponseMessage Customer() => Reply(JsonSerializer.Serialize(new { customer = new { id = 7, reference = _customerReference } }));
        private HttpResponseMessage Subscription() => Reply(JsonSerializer.Serialize(new { subscription = new { id = 42, reference = _subscriptionReference, state = "active", product_price_in_cents = 2900, customer = new { id = 7, reference = _customerReference }, product = new { handle = "plan" } } }));
        private static HttpResponseMessage Reply(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
