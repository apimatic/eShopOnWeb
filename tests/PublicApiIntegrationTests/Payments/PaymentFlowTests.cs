using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;

namespace PublicApiIntegrationTests.Payments;

/// <summary>Scripted PayPal: records every call and answers from a table.</summary>
internal sealed class PayPalStub : HttpMessageHandler
{
    public List<string> Calls { get; } = new();
    public Dictionary<string, Func<HttpRequestMessage, (HttpStatusCode, string)>> Routes { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var key = $"{request.Method} {request.RequestUri!.AbsolutePath}";
        Calls.Add(key + (request.Content == null ? "" : " " + await request.Content.ReadAsStringAsync(ct)));
        if (!Routes.TryGetValue(key, out var route)) return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        var (status, body) = route(request);
        return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}

[TestClass]
public class PaymentFlowTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTime : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }

    private static string Iso(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

    private static (PaymentService Service, CatalogContext Db, PayPalStub Stub) Build(string authCreated)
    {
        var settings = new PayPalSettings { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" };
        var stub = new PayPalStub();
        stub.Routes["POST /v1/oauth2/token"] = _ => (HttpStatusCode.OK, "{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
        stub.Routes["POST /v2/checkout/orders"] = _ => (HttpStatusCode.Created, "{\"id\":\"ORD1\",\"status\":\"CREATED\"}");
        stub.Routes["POST /v2/checkout/orders/ORD1/authorize"] = _ => (HttpStatusCode.Created,
            "{\"id\":\"ORD1\",\"status\":\"COMPLETED\",\"purchase_units\":[{\"payments\":{\"authorizations\":[{\"id\":\"AUTH1\",\"status\":\"CREATED\"," +
            $"\"amount\":{{\"currency_code\":\"USD\",\"value\":\"47.50\"}},\"create_time\":\"{authCreated}\",\"expiration_time\":\"{Iso(Now.AddDays(25))}\"}}]}}}}]}}");
        stub.Routes["GET /v2/payments/authorizations/AUTH1"] = _ => (HttpStatusCode.OK,
            $"{{\"id\":\"AUTH1\",\"status\":\"CREATED\",\"amount\":{{\"currency_code\":\"USD\",\"value\":\"47.50\"}},\"create_time\":\"{authCreated}\",\"expiration_time\":\"{Iso(Now.AddDays(25))}\"}}");

        var options = new PayPalServerSdkClientOptions { Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" } };
        options.Server.Default.Sandbox.BaseUrl = "http://paypal.stub";
        var client = new PayPalServerSdkClient(new HttpClient(stub), options);
        var gateway = new PayPalGateway(client, settings, NullLogger<PayPalGateway>.Instance);

        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var address = new Address("s", "c", "", "n", "z");
        var item = new OrderItem(new CatalogItemOrdered(1, "Mug", "http://pic"), 9.50m, 5);
        db.Orders.Add(Order.CreateAwaitingPayment("shopper", address, new List<OrderItem> { item }));
        db.SaveChanges();

        var service = new PaymentService(db, gateway, settings, new PaymentLocks(), NullLogger<PaymentService>.Instance, new FixedTime());
        return (service, db, stub);
    }

    private static readonly CardInput Card = new("4111111111111111", "2030-12", "123", "Test");

    [TestMethod]
    public async Task Authorize_HoldsExactTotal_AndRepeatDoesNotAuthorizeTwice()
    {
        var (service, db, stub) = Build(Iso(Now));
        var first = await service.PayAsync("shopper", 1, Card, null, default);
        var second = await service.PayAsync("shopper", 1, Card, null, default);

        Assert.AreEqual("Authorized", first.Payment!.State);
        Assert.AreEqual(47.50m, first.Payment.Amount);
        Assert.AreEqual(1, stub.Calls.Count(c => c.StartsWith("POST /v2/checkout/orders/ORD1/authorize")));
        Assert.IsTrue(stub.Calls.Any(c => c.Contains("\"value\":\"47.50\"")));
        Assert.AreEqual(first.Payment.AuthorizationId, second.Payment!.AuthorizationId);
        Assert.IsFalse(db.Payments.AsNoTracking().Any(p => p.Attempt > 1));
    }

    [TestMethod]
    public async Task Pay_ForAnotherShoppersOrder_IsNotFound()
    {
        var (service, _, stub) = Build(Iso(Now));
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.PayAsync("someone-else", 1, Card, null, default));
        Assert.AreEqual(404, ex.StatusCode);
        Assert.AreEqual(0, stub.Calls.Count(c => c.Contains("/v2/")));
    }

    [TestMethod]
    public async Task Fulfil_RenewsAStaleAuthorization_ThenCaptures()
    {
        var (service, _, stub) = Build(Iso(Now.AddDays(-10)));
        stub.Routes["POST /v2/payments/authorizations/AUTH1/reauthorize"] = _ => (HttpStatusCode.Created,
            $"{{\"id\":\"AUTH1\",\"status\":\"CREATED\",\"create_time\":\"{Iso(Now)}\",\"expiration_time\":\"{Iso(Now.AddDays(29))}\"}}");
        stub.Routes["POST /v2/payments/authorizations/AUTH1/capture"] = _ => (HttpStatusCode.Created,
            "{\"id\":\"CAP1\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"47.50\"}," +
            "\"seller_receivable_breakdown\":{\"gross_amount\":{\"currency_code\":\"USD\",\"value\":\"47.50\"},\"paypal_fee\":{\"currency_code\":\"USD\",\"value\":\"1.79\"},\"net_amount\":{\"currency_code\":\"USD\",\"value\":\"45.71\"}}}");

        await service.PayAsync("shopper", 1, Card, null, default);
        var fulfilled = await service.FulfilAsync(1, default);

        Assert.AreEqual("Captured", fulfilled.Payment!.State);
        Assert.AreEqual("CAP1", fulfilled.Payment.CaptureId);
        Assert.AreEqual(1.79m, fulfilled.Payment.PayPalFee);
        Assert.AreEqual(45.71m, fulfilled.Payment.NetAmount);
        var reauth = stub.Calls.FindIndex(c => c.StartsWith("POST /v2/payments/authorizations/AUTH1/reauthorize"));
        var capture = stub.Calls.FindIndex(c => c.StartsWith("POST /v2/payments/authorizations/AUTH1/capture"));
        Assert.IsTrue(reauth >= 0 && reauth < capture, "reauthorize must precede capture");
    }

    [TestMethod]
    public async Task Fulfil_AuthorizationTooOldToRenew_ExplainsWhatTheOperatorCanDo()
    {
        var (service, _, stub) = Build(Iso(Now.AddDays(-40)));
        await service.PayAsync("shopper", 1, Card, null, default);
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.FulfilAsync(1, default));
        Assert.AreEqual(409, ex.StatusCode);
        Assert.AreEqual("authorization_not_renewable", ex.Code);
        StringAssert.Contains(ex.Message, "Cancel this order");
        Assert.AreEqual(0, stub.Calls.Count(c => c.Contains("/capture")));
    }

    [TestMethod]
    public async Task Refund_SameKeyDoesNotRefundTwice_AndNeverExceedsCaptured()
    {
        var (service, _, stub) = Build(Iso(Now));
        stub.Routes["POST /v2/payments/authorizations/AUTH1/capture"] = _ => (HttpStatusCode.Created,
            "{\"id\":\"CAP1\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"47.50\"}}");
        stub.Routes["GET /v2/payments/captures/CAP1"] = _ => (HttpStatusCode.OK, "{\"id\":\"CAP1\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"47.50\"}}");
        var n = 0;
        stub.Routes["POST /v2/payments/captures/CAP1/refund"] = _ => (HttpStatusCode.Created,
            $"{{\"id\":\"REF{++n}\",\"status\":\"COMPLETED\",\"amount\":{{\"currency_code\":\"USD\",\"value\":\"20.00\"}}}}");
        await service.PayAsync("shopper", 1, Card, null, default);
        await service.FulfilAsync(1, default);

        var a = await service.RefundAsync("shopper", 1, "key-1", 20m, default);
        var again = await service.RefundAsync("shopper", 1, "key-1", 20m, default);
        var b = await service.RefundAsync("shopper", 1, "key-2", 20m, default);

        Assert.AreEqual(a.RefundId, again.RefundId);
        Assert.IsTrue(again.Replayed);
        Assert.AreNotEqual(a.RefundId, b.RefundId);
        Assert.AreEqual(2, stub.Calls.Count(c => c.StartsWith("POST /v2/payments/captures/CAP1/refund")));

        var over = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.RefundAsync("shopper", 1, "key-3", 10m, default));
        Assert.AreEqual("refund_exceeds_captured", over.Code);
        var conflict = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.RefundAsync("shopper", 1, "key-1", 5m, default));
        Assert.AreEqual(409, conflict.StatusCode);
    }

    [TestMethod]
    public void CardValidation_NormalisesExpiry_AndRejectsBadInput()
    {
        var card = PaymentMethodService.ValidateCard("4111 1111 1111 1111", "12/30", "123", " Jo ");
        Assert.AreEqual("4111111111111111", card.Number);
        Assert.AreEqual("2030-12", card.Expiry);
        Assert.IsFalse(card.ToString().Contains("4111"));
        Assert.ThrowsException<PaymentException>(() => PaymentMethodService.ValidateCard("12", "2030-12", "123", null));
        Assert.ThrowsException<PaymentException>(() => PaymentMethodService.ValidateCard("4111111111111111", "2030-13", "123", null));
    }

    [TestMethod]
    public void Settings_RefuseBlankCredentials_AndNonSandboxWithoutBaseUrl()
    {
        var ok = new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "usd" };
        ok.Validate();
        Assert.ThrowsException<InvalidOperationException>(() => new PayPalSettings { ClientId = "a", ClientSecret = " ", Environment = "sandbox", Currency = "USD" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() => new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "USD" }.Validate());
        new PayPalSettings { ClientId = "a", ClientSecret = "b", Environment = "live", Currency = "USD", BaseUrl = "https://example.test" }.Validate();
    }
}
