#nullable enable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

[TestClass]
public class PaymentEndpointsTest
{
    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(s => s.AddSingleton<IPaymentGateway, StubGateway>()));
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static readonly object Card = new
    {
        number = "4111111111111111",
        expiry = "2030-12",
        securityCode = "123",
        name = "Test Shopper",
        billingAddress = new { line1 = "1 Main St", city = "San Jose", state = "CA", postalCode = "95131", countryCode = "US" },
    };

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 1, quantity = 1 } } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-orders")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/payment-methods")).StatusCode);
    }

    [TestMethod]
    public async Task OperatorActionsRequireTheAdministratorRole()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/orders/1/fulfil", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync("api/orders/1/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/reconciliation?from=2026-12-01T00:00:00Z&to=2026-12-02T00:00:00Z")).StatusCode);
    }

    [TestMethod]
    public async Task PayFulfilRefundThroughTheApi()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var admin = Client(ApiTokenHelper.GetAdminUserToken());

        var created = await shopper.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 1, quantity = 2 } } });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var orderId = (await Json(created)).GetProperty("orderId").GetInt32();

        var paid = await shopper.PostAsJsonAsync($"api/orders/{orderId}/pay", new { card = Card });
        Assert.AreEqual(HttpStatusCode.OK, paid.StatusCode);
        var payment = (await Json(paid)).GetProperty("order").GetProperty("payment");
        Assert.AreEqual("Authorized", payment.GetProperty("status").GetString());

        // Another shopper cannot see or act on this order.
        var stranger = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.NotFound, (await stranger.PostAsJsonAsync($"api/orders/{orderId}/refunds", new { amount = 1, idempotencyKey = "x1" })).StatusCode);

        var fulfilled = await admin.PostAsync($"api/orders/{orderId}/fulfil", null);
        Assert.AreEqual(HttpStatusCode.OK, fulfilled.StatusCode);
        var capture = (await Json(fulfilled)).GetProperty("order").GetProperty("payment").GetProperty("capture");
        Assert.AreEqual(1.81m, capture.GetProperty("payPalFee").GetDecimal());

        var key = "k-" + Guid.NewGuid().ToString("N")[..10];
        var refund = await shopper.PostAsJsonAsync($"api/orders/{orderId}/refunds", new { amount = 5.00m, idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.Created, refund.StatusCode);
        var refundId = (await Json(refund)).GetProperty("refundId").GetString();
        Assert.IsFalse(string.IsNullOrEmpty(refundId));

        var repeat = await shopper.PostAsJsonAsync($"api/orders/{orderId}/refunds", new { amount = 5.00m, idempotencyKey = key });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(refundId, (await Json(repeat)).GetProperty("refundId").GetString());

        var tooMuch = await shopper.PostAsJsonAsync($"api/orders/{orderId}/refunds", new { amount = 1000m, idempotencyKey = key + "b" });
        Assert.AreEqual(HttpStatusCode.BadRequest, tooMuch.StatusCode);

        var mine = await Json(await shopper.GetAsync("api/my-orders"));
        var found = false;
        foreach (var o in mine.GetProperty("orders").EnumerateArray())
        {
            if (o.GetProperty("orderId").GetInt32() == orderId)
            {
                found = true;
                Assert.AreEqual("PartiallyRefunded", o.GetProperty("payment").GetProperty("status").GetString());
            }
        }
        Assert.IsTrue(found);
    }

    [TestMethod]
    public async Task SavedCardLifecycleThroughTheApi()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var other = Client(ApiTokenHelper.GetAdminUserToken());

        var saved = await shopper.PostAsJsonAsync("api/payment-methods", Card);
        Assert.AreEqual(HttpStatusCode.Created, saved.StatusCode);
        var body = await Json(saved);
        var id = body.GetProperty("paymentMethodId").GetInt32();
        Assert.AreEqual("1111", body.GetProperty("paymentMethod").GetProperty("lastDigits").GetString());
        Assert.IsFalse((await saved.Content.ReadAsStringAsync()).Contains("4111111111111111"));

        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/payment-methods/{id}")).StatusCode);

        var order = await Json(await shopper.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 2, quantity = 1 } } }));
        var paid = await shopper.PostAsJsonAsync($"api/orders/{order.GetProperty("orderId").GetInt32()}/pay", new { paymentMethodId = id });
        Assert.AreEqual(HttpStatusCode.OK, paid.StatusCode);

        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/payment-methods/{id}")).StatusCode);
        var list = await Json(await shopper.GetAsync("api/payment-methods"));
        foreach (var m in list.GetProperty("paymentMethods").EnumerateArray())
        {
            Assert.AreNotEqual(id, m.GetProperty("paymentMethodId").GetInt32());
        }
        var order2 = await Json(await shopper.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 2, quantity = 1 } } }));
        var refused = await shopper.PostAsJsonAsync($"api/orders/{order2.GetProperty("orderId").GetInt32()}/pay", new { paymentMethodId = id });
        Assert.AreEqual(HttpStatusCode.NotFound, refused.StatusCode);
    }

    [TestMethod]
    public async Task ReconciliationValidatesItsRange()
    {
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.GetAsync("api/reconciliation?from=yesterday&to=today")).StatusCode);
        var ok = await admin.GetAsync($"api/reconciliation?from={DateTime.UtcNow.AddDays(-2):yyyy-MM-ddTHH:mm:ssZ}&to={DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        Assert.IsTrue((await Json(ok)).GetProperty("complete").GetBoolean());
    }

    /// <summary>Minimal stand-in for PayPal so the API surface can be exercised without network calls.</summary>
    private sealed class StubGateway : IPaymentGateway
    {
        private int _seq;
        private string Next(string p) => p + Interlocked.Increment(ref _seq);
        public string Currency => "USD";

        public Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand c, CancellationToken ct) =>
            Task.FromResult(new AuthorizationResult(AuthorizationOutcome.Authorized, Next("O"), Next("A"), "CREATED", c.Amount, c.Currency,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(29), "VISA", "1111", null));
        public Task<AuthorizationResult> FindAuthorizationAsync(string id, CancellationToken ct) => throw new NotSupportedException();
        public Task<AuthorizationSnapshot> GetAuthorizationAsync(string id, CancellationToken ct) =>
            Task.FromResult(new AuthorizationSnapshot(id, "CREATED", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(29)));
        public Task<AuthorizationSnapshot> ReauthorizeAsync(string id, decimal a, string c, string r, CancellationToken ct) => throw new NotSupportedException();
        public Task<CaptureResult> CaptureAsync(string id, decimal a, string c, string i, string r, string? o, CancellationToken ct) =>
            Task.FromResult(new CaptureResult(Next("C"), "COMPLETED", a, c, 1.81m, a - 1.81m));
        public Task<CaptureResult?> FindCaptureAsync(string o, CancellationToken ct) => Task.FromResult<CaptureResult?>(null);
        public Task<AuthorizationSnapshot> VoidAsync(string id, string r, CancellationToken ct) =>
            Task.FromResult(new AuthorizationSnapshot(id, "VOIDED", null, null, null));
        public Task<RefundResult> RefundAsync(string cap, decimal a, string c, string r, string cu, string? o, CancellationToken ct) =>
            Task.FromResult(new RefundResult(Next("R"), "COMPLETED", a));
        public Task<VaultedCard> VaultCardAsync(CardDetails card, string? cust, string r, CancellationToken ct) =>
            Task.FromResult(new VaultedCard(Next("T"), cust ?? "CUST", "VISA", card.LastDigits, card.Expiry));
        public Task<VaultedCard?> FindVaultedCardAsync(string cust, string l, string e, IReadOnlySet<string> k, CancellationToken ct) =>
            Task.FromResult<VaultedCard?>(null);
        public Task DeleteVaultedCardAsync(string id, CancellationToken ct) => Task.CompletedTask;
        public Task<TransactionSearchResult> SearchTransactionsAsync(DateTimeOffset f, DateTimeOffset t, CancellationToken ct) =>
            Task.FromResult(new TransactionSearchResult(Array.Empty<ProviderTransaction>(), true, null, 1, null));
    }
}
