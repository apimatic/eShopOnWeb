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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;

namespace PublicApiIntegrationTests.Payments;

/// <summary>PaymentService against a scripted PayPal (HttpClient stub seam): the paths the live sandbox cannot be made to take.</summary>
[TestClass]
public class PaymentServiceTests
{
    private sealed class FakePayPal : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public Func<HttpRequestMessage, (HttpStatusCode, string)?> Override = _ => null;
        public int DropNextCaptures;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            var path = req.RequestUri!.AbsolutePath;
            Calls.Add($"{req.Method} {path}");
            if (path.EndsWith("/capture") && DropNextCaptures-- > 0) throw new HttpRequestException("connection reset");
            if (Override(req) is { } o) return Json(o.Item1, o.Item2);
            if (path == "/v1/oauth2/token") return Json(HttpStatusCode.OK, """{"access_token":"t","token_type":"Bearer","expires_in":3600}""");
            if (path.EndsWith("/capture")) return Json(HttpStatusCode.Created,
                """{"id":"CAP1","status":"COMPLETED","amount":{"currency_code":"USD","value":"20.00"},"seller_receivable_breakdown":{"gross_amount":{"currency_code":"USD","value":"20.00"},"paypal_fee":{"currency_code":"USD","value":"0.88"},"net_amount":{"currency_code":"USD","value":"19.12"}}}""");
            if (path.EndsWith("/reauthorize")) return Json(HttpStatusCode.Created,
                """{"id":"AUTH2","status":"CREATED","amount":{"currency_code":"USD","value":"20.00"},"expiration_time":"2099-01-01T00:00:00Z"}""");
            if (path.EndsWith("/refund")) return Json(HttpStatusCode.Created, RefundBody(await req.Content!.ReadAsStringAsync(ct)));
            return Json(HttpStatusCode.NotFound, """{"name":"RESOURCE_NOT_FOUND","message":"nope","debug_id":"dbg"}""");
        }

        private static string RefundBody(string body)
        {
            var amount = System.Text.Json.JsonDocument.Parse(body).RootElement.TryGetProperty("amount", out var a) ? a.GetProperty("value").GetString() : "20.00";
            return $$$"""{"id":"REF{{{Guid.NewGuid():N}}}","status":"COMPLETED","amount":{"currency_code":"USD","value":"{{{amount}}}"}}""";
        }

        private static HttpResponseMessage Json(HttpStatusCode code, string body) =>
            new(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class Uri : IUriComposer { public string ComposePicUri(string p) => p; }

    private static (PaymentService Service, CatalogContext Db, FakePayPal Fake, KeyedGate Gate) Create()
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var fake = new FakePayPal();
        var client = new PayPalServerSdkClient(new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan },
            new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
                Retry = RetryOptions.Disabled(),
            });
        var settings = Options.Create(new PayPalSettings { ClientId = "id", ClientSecret = "secret", Environment = "sandbox", Currency = "USD" });
        var gate = new KeyedGate();
        var service = new PaymentService(db, new PayPalGateway(client, settings, NullLogger<PayPalGateway>.Instance), gate, new Uri(), NullLogger<PaymentService>.Instance);
        return (service, db, fake, gate);
    }

    private static async Task<int> SeedAuthorizedAsync(CatalogContext db, string buyer, TimeSpan authAge)
    {
        var order = new Order(buyer, new Address("s", "c", "st", "co", "z"),
            [new OrderItem(new CatalogItemOrdered(1, "Thing", "pic"), 10m, 2)]);
        db.PaymentRecords.Add(new PaymentRecord
        {
            Order = order, BuyerId = buyer, Currency = "USD", Amount = 20m, State = PaymentStates.Authorized,
            PayPalOrderId = "PO1", AuthorizationId = "AUTH1", AuthorizationStatus = "CREATED", AuthorizedAmount = 20m,
            AuthorizedAt = DateTimeOffset.UtcNow - authAge, AuthorizationExpiresAt = DateTimeOffset.UtcNow - authAge + TimeSpan.FromDays(29),
        });
        await db.SaveChangesAsync();
        return order.Id;
    }

    [TestMethod]
    public async Task Fulfil_CapturesAndRecordsFeeAndNet()
    {
        var (svc, db, fake, _) = Create();
        var id = await SeedAuthorizedAsync(db, "u", TimeSpan.FromHours(1));

        var v = await svc.FulfilAsync(id, default);

        Assert.AreEqual("Captured", v.State);
        Assert.AreEqual(0.88m, v.Capture!.PayPalFee);
        Assert.AreEqual(19.12m, v.Capture.NetAmount);
        CollectionAssert.DoesNotContain(fake.Calls, "POST /v2/payments/authorizations/AUTH1/reauthorize");

        // A repeat is the same intent: no second capture.
        await svc.FulfilAsync(id, default);
        Assert.AreEqual(1, fake.Calls.Count(c => c.EndsWith("/capture")));
    }

    [TestMethod]
    public async Task Fulfil_StaleAuthorization_IsRenewedThenCaptured()
    {
        var (svc, db, fake, _) = Create();
        var id = await SeedAuthorizedAsync(db, "u", TimeSpan.FromDays(5));

        var v = await svc.FulfilAsync(id, default);

        Assert.AreEqual("Captured", v.State);
        Assert.AreEqual(1, v.Authorization!.Reauthorizations);
        var reauth = fake.Calls.IndexOf("POST /v2/payments/authorizations/AUTH1/reauthorize");
        var capture = fake.Calls.IndexOf("POST /v2/payments/authorizations/AUTH2/capture");
        Assert.IsTrue(reauth >= 0 && capture > reauth, string.Join(" | ", fake.Calls));
    }

    [TestMethod]
    public async Task Fulfil_UnrenewableAuthorization_SaysSoInOperatorTerms()
    {
        var (svc, db, fake, _) = Create();
        fake.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/reauthorize") || r.RequestUri.AbsolutePath.EndsWith("/capture")
            ? (HttpStatusCode.UnprocessableEntity, """{"name":"UNPROCESSABLE_ENTITY","message":"x","debug_id":"dbg9","details":[{"issue":"AUTHORIZATION_EXPIRED"}]}""")
            : null;
        var id = await SeedAuthorizedAsync(db, "u", TimeSpan.FromDays(40));

        var ex = await Assert.ThrowsExceptionAsync<PaymentApiException>(() => svc.FulfilAsync(id, default));

        Assert.AreEqual(409, ex.Status);
        StringAssert.Contains(ex.Message, "AUTH1");
        StringAssert.Contains(ex.Message, "could not be renewed");
        StringAssert.Contains(ex.Message, "Cancel the order");
        Assert.AreEqual(PaymentStates.Authorized, (await db.PaymentRecords.SingleAsync()).State);
    }

    [TestMethod]
    public async Task Refund_IsIdempotentPerKey_AndNeverExceedsCapture()
    {
        var (svc, db, fake, _) = Create();
        var id = await SeedAuthorizedAsync(db, "u", TimeSpan.FromHours(1));
        await svc.FulfilAsync(id, default);

        var (r1, _) = await svc.RefundAsync("u", id, "k1", 5m, default);
        var (r1b, _) = await svc.RefundAsync("u", id, "k1", 5m, default);
        var (r2, _) = await svc.RefundAsync("u", id, "k2", 5m, default);

        Assert.AreEqual(r1.RefundId, r1b.RefundId);
        Assert.AreNotEqual(r1.RefundId, r2.RefundId);
        Assert.AreEqual(2, fake.Calls.Count(c => c.EndsWith("/refund")));
        await Assert.ThrowsExceptionAsync<PaymentApiException>(() => svc.RefundAsync("u", id, "k1", 6m, default));   // same key, other amount
        var over = await Assert.ThrowsExceptionAsync<PaymentApiException>(() => svc.RefundAsync("u", id, "k3", 10.01m, default));
        Assert.AreEqual(422, over.Status);

        var (rest, order) = await svc.RefundAsync("u", id, "k4", null, default);
        Assert.AreEqual(10m, rest.Amount);
        Assert.AreEqual("Refunded", order.State);
    }

    [TestMethod]
    public async Task OtherShoppers_CannotSeeOrActOnAnOrder()
    {
        var (svc, db, _, _) = Create();
        var id = await SeedAuthorizedAsync(db, "alice", TimeSpan.FromHours(1));

        var ex = await Assert.ThrowsExceptionAsync<PaymentApiException>(() => svc.RefundAsync("mallory", id, "k", 1m, default));
        Assert.AreEqual(404, ex.Status);
        ex = await Assert.ThrowsExceptionAsync<PaymentApiException>(() => svc.PayAsync("mallory", id, new PayWith(null, "tok"), default));
        Assert.AreEqual(404, ex.Status);
        Assert.AreEqual(0, (await svc.MyOrdersAsync("mallory", default)).Count);
        Assert.AreEqual(1, (await svc.MyOrdersAsync("alice", default)).Count);
    }

    [TestMethod]
    public async Task KeyedGate_ForgetsKeys_WhenNobodyIsWaiting()
    {
        var gate = new KeyedGate();
        var holders = await Task.WhenAll(Enumerable.Range(0, 50).Select(async i =>
        {
            using var _ = await gate.EnterAsync("k" + (i % 5));
            await Task.Delay(1);
            return 1;
        }));
        Assert.AreEqual(50, holders.Length);
        Assert.AreEqual(0, gate.Count);
    }

    [TestMethod]
    public async Task Fulfil_ConnectionDroppedMidCapture_IsReplayedUnderTheSameRequestId_AndSucceeds()
    {
        var (svc, db, fake, _) = Create();
        fake.DropNextCaptures = 1;
        var id = await SeedAuthorizedAsync(db, "u", TimeSpan.FromHours(1));

        var v = await svc.FulfilAsync(id, default);

        Assert.AreEqual("Captured", v.State);
        Assert.AreEqual(2, fake.Calls.Count(c => c.EndsWith("/capture")));   // dropped, then replayed (PayPal-Request-Id dedupes at PayPal)
    }
}
