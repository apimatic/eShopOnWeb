using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace PublicApiIntegrationTests.Payments;

/// <summary>Payment rules exercised against a stubbed PayPal (the real SDK client over a fake HTTP handler).</summary>
[TestClass]
public class PaymentFlowTests
{
    private sealed class Stub : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Query, string? Body)> Calls { get; } = new();
        public Func<HttpRequestMessage, string?, (HttpStatusCode, string)?>? Override { get; set; }
        public Dictionary<string, string> Auth { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, request.RequestUri!.Host + path, request.RequestUri.Query, body));
            (HttpStatusCode, string)? r = null;
            if (path.EndsWith("/v1/oauth2/token"))
                r = (HttpStatusCode.OK, """{"access_token":"t","token_type":"Bearer","expires_in":3600}""");
            r ??= Override?.Invoke(request, body);
            r ??= (HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"nope","debug_id":"dbg"}""");
            return new HttpResponseMessage(r.Value.Item1)
            {
                Content = new StringContent(r.Value.Item2, System.Text.Encoding.UTF8, "application/json"),
                RequestMessage = request,
            };
        }
    }

    private static (OrderPaymentService Service, CatalogContext Db, Stub Stub) Build(Action<PayPalServerSdkClientOptions>? tweak = null)
    {
        var stub = new Stub();
        var settings = Options.Create(new PayPalSettings { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" });
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
            Retry = RetryOptions.Disabled(),
        };
        tweak?.Invoke(options);
        var client = new PayPalServerSdkClient(new HttpClient(stub), options);
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var gateway = new PayPalGateway(client, settings, NullLogger<PayPalGateway>.Instance);
        return (new OrderPaymentService(db, gateway, settings, new PaymentTurns(), NullLogger<OrderPaymentService>.Instance), db, stub);
    }

    private static async Task<int> SeedAuthorizedOrder(CatalogContext db, DateTimeOffset expires, decimal total = 20m)
    {
        var order = new Order("shopper@test", new Address("s", "c", "st", "co", "z"),
            new List<OrderItem> { new(new CatalogItemOrdered(1, "thing", "pic.png"), total, 1) });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id, BuyerId = "shopper@test", Amount = total, Currency = "USD", State = PaymentState.Authorized,
            PayPalOrderId = "PO1", AuthorizationId = "AUTH1", AuthorizationStatus = "CREATED", AuthorizationExpiresAt = expires,
        });
        await db.SaveChangesAsync();
        return order.Id;
    }

    private static string AuthJson(DateTimeOffset expires) =>
        $$"""{"id":"AUTH1","status":"CREATED","amount":{"currency_code":"USD","value":"20.00"},"expiration_time":"{{expires:yyyy-MM-ddTHH:mm:ssZ}}"}""";

    private const string CaptureJson =
        """{"id":"CAP1","status":"COMPLETED","amount":{"currency_code":"USD","value":"20.00"},"final_capture":true,"seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"20.00"},"paypal_fee":{"currency_code":"USD","value":"0.88"},"net_amount":{"currency_code":"USD","value":"19.12"}}}""";

    [TestMethod]
    public async Task Fulfil_RenewsAStaleAuthorizationThenCapturesAndStoresFeeAndNet()
    {
        var (service, db, stub) = Build();
        var id = await SeedAuthorizedOrder(db, DateTimeOffset.UtcNow.AddDays(-1));
        var reauthorized = false;
        stub.Override = (req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.EndsWith("/reauthorize")) { reauthorized = true; return (HttpStatusCode.Created, """{"id":"AUTH1","status":"CREATED"}"""); }
            if (p.EndsWith("/capture")) return (HttpStatusCode.Created, CaptureJson);
            if (p.EndsWith("/authorizations/AUTH1"))
                return (HttpStatusCode.OK, AuthJson(reauthorized ? DateTimeOffset.UtcNow.AddDays(29) : DateTimeOffset.UtcNow.AddDays(-1)));
            return null;
        };

        var view = await service.FulfilAsync(id, default);

        Assert.AreEqual("Fulfilled", view.Payment.State);
        Assert.AreEqual(20.00m, view.Payment.CapturedAmount);
        Assert.AreEqual(0.88m, view.Payment.PayPalFee);
        Assert.AreEqual(19.12m, view.Payment.NetProceeds);
        Assert.AreEqual(1, view.Payment.ReauthorizationCount);
        var order = stub.Calls.Where(c => c.Method == HttpMethod.Post && !c.Path.EndsWith("/token")).Select(c => c.Path).ToList();
        Assert.IsTrue(order.FindIndex(p => p.EndsWith("/reauthorize")) < order.FindIndex(p => p.EndsWith("/capture")));
    }

    [TestMethod]
    public async Task Fulfil_WhenAuthorizationCannotBeRenewed_SaysSoInOperatorTermsAndDoesNotCapture()
    {
        var (service, db, stub) = Build();
        var id = await SeedAuthorizedOrder(db, DateTimeOffset.UtcNow.AddDays(-40));
        stub.Override = (req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.EndsWith("/reauthorize"))
                return (HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY","message":"x","debug_id":"d","details":[{"issue":"REAUTHORIZATION_NOT_ALLOWED"}]}""");
            if (p.EndsWith("/authorizations/AUTH1")) return (HttpStatusCode.OK, AuthJson(DateTimeOffset.UtcNow.AddDays(-40)));
            return null;
        };

        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.FulfilAsync(id, default));

        Assert.AreEqual(409, ex.StatusCode);
        Assert.AreEqual("authorization_expired", ex.Code);
        StringAssert.Contains(ex.Message, $"order {id}");
        StringAssert.Contains(ex.Message, "cancel");
        Assert.IsFalse(stub.Calls.Any(c => c.Path.EndsWith("/capture")));
    }

    [TestMethod]
    public async Task Refund_SameKeyDoesNotRefundTwice_AndNeverExceedsWhatWasCaptured()
    {
        var (service, db, stub) = Build();
        var id = await SeedAuthorizedOrder(db, DateTimeOffset.UtcNow.AddDays(1));
        var pay = await db.OrderPayments.SingleAsync();
        pay.State = PaymentState.Fulfilled; pay.CaptureId = "CAP1"; pay.CapturedAmount = 20m;
        await db.SaveChangesAsync();
        var n = 0;
        stub.Override = (req, _) =>
        {
            var p = req.RequestUri!.AbsolutePath;
            if (p.EndsWith("/refund")) { n++; return (HttpStatusCode.Created, "{\"id\":\"REF" + n + "\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"12.00\"}}"); }
            if (p.Contains("/refunds/")) return (HttpStatusCode.OK, """{"id":"REF1","status":"COMPLETED","amount":{"currency_code":"USD","value":"12.00"}}""");
            return null;
        };

        var first = await service.RefundAsync(id, "shopper@test", "key-1", 12m, default);
        var again = await service.RefundAsync(id, "shopper@test", "key-1", 12m, default);
        Assert.IsFalse(first.Replayed);
        Assert.IsTrue(again.Replayed);
        Assert.AreEqual(first.Refund.RefundId, again.Refund.RefundId);
        Assert.AreEqual(1, stub.Calls.Count(c => c.Path.EndsWith("/refund")));

        // a distinct partial refund is legitimate, but only up to the remainder (8.00)
        var ex = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.RefundAsync(id, "shopper@test", "key-2", 9m, default));
        Assert.AreEqual("refund_exceeds_captured", ex.Code);
        var second = await service.RefundAsync(id, "shopper@test", "key-3", 8m, default);
        Assert.AreEqual("Refunded", second.Order.Payment.State);

        // another shopper can neither see nor act on the order
        var other = await Assert.ThrowsExceptionAsync<PaymentException>(() => service.RefundAsync(id, "other@test", "key-9", 1m, default));
        Assert.AreEqual(404, other.StatusCode);
    }

    [TestMethod]
    public async Task Reconciliation_WalksEveryPageOfEveryWindow()
    {
        var (service, _, stub) = Build();
        stub.Override = (req, _) =>
        {
            if (!req.RequestUri!.AbsolutePath.EndsWith("/v1/reporting/transactions")) return null;
            var q = req.RequestUri.Query;
            var page = q.Contains("page=2") ? 2 : 1;
            return (HttpStatusCode.OK, "{\"transaction_details\":[{\"transaction_info\":{\"transaction_id\":\"T" + page + "-" + (Math.Abs(q.GetHashCode()) % 1000) + "\",\"transaction_event_code\":\"T0006\",\"transaction_amount\":{\"currency_code\":\"USD\",\"value\":\"1.00\"}}}],\"page\":" + page + ",\"total_pages\":2,\"total_items\":2}");
        };
        var to = DateTimeOffset.UtcNow.AddHours(-5);

        var report = await service.ReconcileAsync(to.AddDays(-40), to, default);

        Assert.AreEqual(2, report.Windows);                // 40 days > one 31-day PayPal call
        Assert.AreEqual(4, report.PagesFetched);           // 2 pages in each window
        Assert.IsTrue(report.Complete);
        Assert.AreEqual(4, report.Rows.Count(r => r.Status == "paypal_only"));
    }

    [TestMethod]
    public async Task BaseUrlOverride_IsUsedForTheTokenRequestAndEveryCall()
    {
        var (service, db, stub) = Build(o => o.Server.Default.Sandbox.BaseUrl = "https://paypal.example.test");
        var id = await SeedAuthorizedOrder(db, DateTimeOffset.UtcNow.AddDays(1));
        stub.Override = (req, _) => req.RequestUri!.AbsolutePath.Contains("/authorizations/") ? (HttpStatusCode.OK, AuthJson(DateTimeOffset.UtcNow.AddDays(2))) : null;

        await service.PayAsync(id, "shopper@test", new PayInput(null, null), default).ContinueWith(_ => { });  // already authorized: read-only repeat

        Assert.IsTrue(stub.Calls.Count >= 2);
        Assert.IsTrue(stub.Calls.All(c => c.Path.StartsWith("paypal.example.test")), string.Join(",", stub.Calls.Select(c => c.Path)));
        Assert.IsTrue(stub.Calls.Any(c => c.Path.EndsWith("/v1/oauth2/token")));
    }

    [TestMethod]
    public void Settings_RefuseToStartWithoutCredentials()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            new PayPalSettings { ClientId = " ", ClientSecret = "x", Environment = "sandbox", Currency = "USD" }.Validate());
        Assert.ThrowsException<InvalidOperationException>(() =>
            new PayPalSettings { ClientId = "x", ClientSecret = null, Environment = "sandbox", Currency = "USD" }.Validate());
        new PayPalSettings { ClientId = "x", ClientSecret = "y", Environment = "sandbox", Currency = "USD" }.Validate();
    }

    [TestMethod]
    public void CardInput_NeverPrintsItsDetails()
    {
        var card = new CardInput { Number = "4111111111111111", SecurityCode = "123", Expiry = "2030-12" };
        Assert.IsFalse(card.ToString().Contains("4111"));
    }
}
