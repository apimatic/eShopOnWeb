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
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

/// <summary>Deterministic stand-in for PayPal so endpoint tests never leave the process.</summary>
public sealed class FakePaymentGateway : IPaymentGateway
{
    private int _seq;
    private string Next(string prefix) => $"{prefix}{Interlocked.Increment(ref _seq)}";

    public int AuthorizeCalls;
    public int CaptureCalls;

    public Task<GatewayAuthorizeResult> AuthorizeAsync(GatewayAuthorizeRequest request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref AuthorizeCalls);
        var now = DateTimeOffset.UtcNow;
        return Task.FromResult(new GatewayAuthorizeResult(Next("ORD"), "COMPLETED", GatewayAuthorizationOutcome.Authorized,
            new GatewayAuthorization(Next("AUTH"), "CREATED", request.Amount, request.Currency, now, now.AddDays(29)), "VISA", "1111", null));
    }

    public Task<GatewayAuthorization> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken) =>
        Task.FromResult(new GatewayAuthorization(authorizationId, "CREATED", null, null, DateTimeOffset.UtcNow, null));

    public Task<GatewayAuthorization> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken) =>
        Task.FromResult(new GatewayAuthorization(Next("AUTH"), "CREATED", amount, currency, DateTimeOffset.UtcNow, null));

    public Task<GatewayCapture> CaptureAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref CaptureCalls);
        return Task.FromResult(new GatewayCapture(Next("CAP"), "COMPLETED", amount, currency, 1.00m, amount - 1.00m, DateTimeOffset.UtcNow));
    }

    public Task<GatewayAuthorization> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken) =>
        Task.FromResult(new GatewayAuthorization(authorizationId, "VOIDED", null, null, null, null));

    public Task<GatewayRefund> RefundAsync(string captureId, decimal amount, string currency, string requestId, string customId, CancellationToken cancellationToken) =>
        Task.FromResult(new GatewayRefund(Next("REF"), "COMPLETED", amount));

    public Task<GatewayVaultedCard> VaultCardAsync(CardDetails card, string? payPalCustomerId, string merchantCustomerReference, string requestId, CancellationToken cancellationToken) =>
        Task.FromResult(new GatewayVaultedCard(Next("VAULT"), payPalCustomerId ?? "CUST1", "VISA", card.LastDigits, card.Expiry));

    public Task DeleteVaultedCardAsync(string vaultId, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<GatewayTransactionPage> SearchTransactionsAsync(DateTimeOffset start, DateTimeOffset end, int page, int pageSize, CancellationToken cancellationToken) =>
        Task.FromResult(new GatewayTransactionPage(Array.Empty<GatewayTransaction>(), page, 1, 0, null));

    public TimeSpan MaxSearchWindow => TimeSpan.FromDays(30);
    public int MaxSearchPageSize => 500;
}

[TestClass]
public class PaymentEndpointsTest
{
    private static readonly FakePaymentGateway Gateway = new();
    private static WebApplicationFactory<Program> _factory = null!;

    private const string Card = """{"number":"4111111111111111","expiry":"2030-12","securityCode":"123","name":"Test"}""";

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPaymentGateway>();
            services.AddSingleton<IPaymentGateway>(Gateway);
        }));
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static HttpContent Json(string json) => new StringContent(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<int> PlaceOrder(HttpClient client)
    {
        var response = await client.PostAsync("api/orders", Json("""{"items":[{"catalogItemId":1,"quantity":2}]}"""));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        return (await Body(response)).GetProperty("orderId").GetInt32();
    }

    [TestMethod]
    public async Task Endpoints_RequireAToken()
    {
        var anonymous = Client(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("api/orders", Json("{}"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-orders")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/payment-methods")).StatusCode);
    }

    [TestMethod]
    public async Task OperatorActions_AreAdminOnly()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var orderId = await PlaceOrder(shopper);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync($"api/orders/{orderId}/fulfil", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync($"api/orders/{orderId}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/reconciliation?from=2026-11-01T00:00:00Z&to=2026-11-02T00:00:00Z")).StatusCode);
    }

    [TestMethod]
    public async Task PayFulfilRefund_EndToEnd()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var admin = Client(ApiTokenHelper.GetAdminUserToken());
        var orderId = await PlaceOrder(shopper);

        var pay = await shopper.PostAsync($"api/orders/{orderId}/pay", Json($$"""{"card":{{Card}}}"""));
        Assert.AreEqual(HttpStatusCode.OK, pay.StatusCode);
        var payBody = await Body(pay);
        Assert.AreEqual("Authorized", payBody.GetProperty("payment").GetProperty("status").GetString());
        var before = Gateway.AuthorizeCalls;
        Assert.AreEqual(HttpStatusCode.OK, (await shopper.PostAsync($"api/orders/{orderId}/pay", Json($$"""{"card":{{Card}}}"""))).StatusCode);
        Assert.AreEqual(before, Gateway.AuthorizeCalls, "a repeated pay must not authorize again");

        var fulfil = await admin.PostAsync($"api/orders/{orderId}/fulfil", null);
        Assert.AreEqual(HttpStatusCode.OK, fulfil.StatusCode);
        var capture = (await Body(fulfil)).GetProperty("payment").GetProperty("capture");
        Assert.AreEqual(1.00m, capture.GetProperty("payPalFee").GetDecimal());
        Assert.AreEqual(capture.GetProperty("amount").GetDecimal() - 1.00m, capture.GetProperty("netAmount").GetDecimal());

        var request = new HttpRequestMessage(HttpMethod.Post, $"api/orders/{orderId}/refunds") { Content = Json("""{"amount":1.50}""") };
        request.Headers.Add("Idempotency-Key", "refund-a");
        var refund = await shopper.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.Created, refund.StatusCode);
        var refundId = (await Body(refund)).GetProperty("refundId").GetInt32();

        var repeat = new HttpRequestMessage(HttpMethod.Post, $"api/orders/{orderId}/refunds") { Content = Json("""{"amount":1.50}""") };
        repeat.Headers.Add("Idempotency-Key", "refund-a");
        var repeated = await shopper.SendAsync(repeat);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(refundId, (await Body(repeated)).GetProperty("refundId").GetInt32());

        var tooMuch = await shopper.PostAsync($"api/orders/{orderId}/refunds", Json("""{"amount":1000,"idempotencyKey":"refund-b"}"""));
        Assert.AreEqual(HttpStatusCode.Conflict, tooMuch.StatusCode);

        var mine = await Body(await shopper.GetAsync("api/my-orders"));
        var order = mine.GetProperty("orders").EnumerateArray().Single(o => o.GetProperty("orderId").GetInt32() == orderId);
        Assert.AreEqual("PartiallyRefunded", order.GetProperty("payment").GetProperty("status").GetString());

        // Another shopper (the admin account acting as a shopper) cannot see or refund it.
        var others = await Body(await admin.GetAsync("api/my-orders"));
        Assert.IsFalse(others.GetProperty("orders").EnumerateArray().Any(o => o.GetProperty("orderId").GetInt32() == orderId));
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsync($"api/orders/{orderId}/refunds", Json("""{"idempotencyKey":"x"}"""))).StatusCode);
    }

    [TestMethod]
    public async Task SavedCards_AreScopedToTheirOwner_AndReusableForPayment()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var other = Client(ApiTokenHelper.GetAdminUserToken());

        var save = await shopper.PostAsync("api/payment-methods", Json($$"""{"card":{{Card}}}"""));
        Assert.AreEqual(HttpStatusCode.Created, save.StatusCode);
        var saved = await Body(save);
        var pmId = saved.GetProperty("paymentMethodId").GetInt32();
        Assert.AreEqual("1111", saved.GetProperty("lastDigits").GetString());
        StringAssert.DoesNotMatch(saved.ToString(), new System.Text.RegularExpressions.Regex("4111111111111111"));

        var otherList = await Body(await other.GetAsync("api/payment-methods"));
        Assert.IsFalse(otherList.GetProperty("paymentMethods").EnumerateArray().Any(p => p.GetProperty("paymentMethodId").GetInt32() == pmId));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/payment-methods/{pmId}")).StatusCode);
        var otherOrder = await PlaceOrder(other);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PostAsync($"api/orders/{otherOrder}/pay", Json($$"""{"paymentMethodId":{{pmId}}}"""))).StatusCode);

        var orderId = await PlaceOrder(shopper);
        var pay = await shopper.PostAsync($"api/orders/{orderId}/pay", Json($$"""{"paymentMethodId":{{pmId}}}"""));
        Assert.AreEqual(HttpStatusCode.OK, pay.StatusCode);

        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/payment-methods/{pmId}")).StatusCode);
        var list = await Body(await shopper.GetAsync("api/payment-methods"));
        Assert.IsFalse(list.GetProperty("paymentMethods").EnumerateArray().Any(p => p.GetProperty("paymentMethodId").GetInt32() == pmId));
        var next = await PlaceOrder(shopper);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsync($"api/orders/{next}/pay", Json($$"""{"paymentMethodId":{{pmId}}}"""))).StatusCode);
    }

    [TestMethod]
    public async Task Pay_RequiresExactlyOneInstrument()
    {
        var shopper = Client(ApiTokenHelper.GetNormalUserToken());
        var orderId = await PlaceOrder(shopper);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsync($"api/orders/{orderId}/pay", Json("{}"))).StatusCode);
    }
}
