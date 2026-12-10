using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentFlowTests
{
    private PaymentsApiFactory _factory = null!;

    [TestInitialize]
    public void Start() => _factory = new PaymentsApiFactory();

    [TestCleanup]
    public void Stop() => _factory.Dispose();

    private static decimal Dec(JsonNode? node) => node!.GetValue<decimal>();

    [TestMethod]
    public async Task PayFulfilAndRefund_MoveTheRightAmountsExactlyOnce()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 2), (3, 1));

        var paid = await shopper.PayWithCard(orderId);
        Assert.AreEqual(HttpStatusCode.OK, paid.StatusCode, await paid.Content.ReadAsStringAsync());
        var order = (await paid.ReadJson())["order"]!;
        Assert.AreEqual("PaymentAuthorized", order["status"]!.GetValue<string>());
        // The hold equals the order total to the cent.
        Assert.AreEqual(Dec(order["total"]), Dec(order["payment"]!["authorizedAmount"]));
        Assert.AreEqual("1111", order["payment"]!["card"]!["lastDigits"]!.GetValue<string>());

        var fulfilled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");
        Assert.AreEqual(HttpStatusCode.OK, fulfilled.StatusCode, await fulfilled.Content.ReadAsStringAsync());
        var capture = (await fulfilled.ReadJson())["order"]!["payment"]!["capture"]!;
        var total = Dec(order["total"]);
        Assert.AreEqual(total, Dec(capture["capturedAmount"]));
        Assert.AreEqual(Math.Round(total * 0.0349m + 0.49m, 2), Dec(capture["payPalFee"]));
        Assert.AreEqual(Dec(capture["capturedAmount"]) - Dec(capture["payPalFee"]), Dec(capture["netAmount"]));

        // Fulfilling again does not capture again.
        Assert.AreEqual(HttpStatusCode.OK, (await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil")).StatusCode);
        Assert.AreEqual(1, _factory.PayPal.Captures);

        // Partial refund, its replay under the same key, a second distinct partial refund, then an over-refund.
        var first = await shopper.Refund(orderId, 10m, "refund-a");
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        var firstId = (await first.ReadJson())["refundId"]!.GetValue<string>();

        var replay = await shopper.Refund(orderId, 10m, "refund-a");
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        Assert.AreEqual(firstId, (await replay.ReadJson())["refundId"]!.GetValue<string>());

        var second = await shopper.Refund(orderId, 5m, "refund-b");
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode);
        Assert.AreEqual(2, _factory.PayPal.Refunds);

        var tooMuch = await shopper.Refund(orderId, total, "refund-c");
        Assert.AreEqual(HttpStatusCode.BadRequest, tooMuch.StatusCode);
        Assert.AreEqual(2, _factory.PayPal.Refunds);

        var rest = await shopper.Refund(orderId, null, "refund-rest");
        Assert.AreEqual(HttpStatusCode.Created, rest.StatusCode);
        Assert.AreEqual(total - 15m, Dec((await rest.ReadJson())["amount"]));

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.Refund(orderId, 0.01m, "refund-d")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.Refund(orderId, null, "refund-e")).StatusCode);
        Assert.AreEqual(3, _factory.PayPal.Refunds);

        var mine = await (await shopper.GetAsync("api/my-orders")).ReadJson();
        var listed = mine["orders"]!.AsArray().Single(o => o!["orderId"]!.GetValue<int>() == orderId)!;
        Assert.AreEqual("REFUNDED", listed["paymentStatus"]!.GetValue<string>());
        Assert.AreEqual(3, listed["payment"]!["refunds"]!.AsArray().Count);
        Assert.AreEqual(0m, Dec(listed["payment"]!["refundableAmount"]));
        Assert.AreEqual("REFUNDED", listed["payment"]!["capture"]!["status"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task DoubleClickedPay_AuthorizesOnce()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((2, 1));
        _factory.PayPal.WriteDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(shopper.PayWithCard(orderId), shopper.PayWithCard(orderId));

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }, responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(1, _factory.PayPal.OrdersCreated);
        Assert.AreEqual(1, _factory.PayPal.Authorizations);
    }

    [TestMethod]
    public async Task ConcurrentDistinctRefunds_NeverExceedTheCapture()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((2, 2));
        var total = Dec((await (await shopper.PayWithCard(orderId)).ReadJson())["order"]!["total"]);
        (await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil")).EnsureSuccessStatusCode();
        _factory.PayPal.WriteDelay = TimeSpan.FromMilliseconds(300);

        // Each alone fits; together they would exceed what was captured.
        var amount = Math.Round(total * 0.75m, 2);
        var responses = await Task.WhenAll(shopper.Refund(orderId, amount, "k1"), shopper.Refund(orderId, amount, "k2"));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, _factory.PayPal.Refunds);
    }

    [TestMethod]
    public async Task Cancel_VoidsTheHoldAndBlocksFulfilAndRefund()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();

        var cancelled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/cancel");
        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync());
        var order = (await cancelled.ReadJson())["order"]!;
        Assert.AreEqual("Cancelled", order["status"]!.GetValue<string>());
        Assert.AreEqual("VOIDED", order["payment"]!["authorization"]!["status"]!.GetValue<string>());
        Assert.AreEqual(1, _factory.PayPal.Voids);
        Assert.AreEqual(0, _factory.PayPal.Captures);

        Assert.AreEqual(HttpStatusCode.Conflict, (await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.Refund(orderId, null, "after-cancel")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, (await shopper.PayWithCard(orderId)).StatusCode);
    }

    [TestMethod]
    public async Task SavedCard_IsReusableOwnedAndRemovable()
    {
        var shopperName = PaymentsApiFactory.NewShopper();
        var shopper = _factory.ClientFor(shopperName);
        var other = _factory.ClientFor(PaymentsApiFactory.NewShopper());

        var saved = await shopper.PostAsJsonAsync("api/payment-methods", new { card = PaymentApi.TestCard, alias = "Everyday Visa" });
        Assert.AreEqual(HttpStatusCode.Created, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        var savedJson = await saved.ReadJson();
        var paymentMethodId = savedJson["paymentMethodId"]!.GetValue<int>();
        var raw = savedJson.Text();
        Assert.IsFalse(raw.Contains("4111111111111111"), "full card number must never be returned");
        Assert.AreEqual("1111", savedJson["paymentMethod"]!["lastDigits"]!.GetValue<string>());

        var list = await (await shopper.GetAsync("api/payment-methods")).ReadJson();
        Assert.AreEqual(1, list["paymentMethods"]!.AsArray().Count);
        Assert.AreEqual(0, (await (await other.GetAsync("api/payment-methods")).ReadJson())["paymentMethods"]!.AsArray().Count);

        // A second order is paid with the saved card, without card details.
        var orderId = await shopper.PlaceOrder((3, 2));
        var paid = await shopper.PayWithSavedCard(orderId, paymentMethodId);
        Assert.AreEqual(HttpStatusCode.OK, paid.StatusCode, await paid.Content.ReadAsStringAsync());
        Assert.AreEqual(paymentMethodId, (await paid.ReadJson())["order"]!["payment"]!["card"]!["paymentMethodId"]!.GetValue<int>());

        // Another shopper can neither use nor delete it.
        var othersOrder = await other.PlaceOrder((3, 1));
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PayWithSavedCard(othersOrder, paymentMethodId)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.DeleteAsync($"api/payment-methods/{paymentMethodId}")).StatusCode);

        // Delete: gone from the list, gone from PayPal's vault, unusable to pay.
        Assert.AreEqual(HttpStatusCode.NoContent, (await shopper.DeleteAsync($"api/payment-methods/{paymentMethodId}")).StatusCode);
        Assert.AreEqual(1, _factory.PayPal.TokensDeleted);
        Assert.AreEqual(0, (await (await shopper.GetAsync("api/payment-methods")).ReadJson())["paymentMethods"]!.AsArray().Count);
        var third = await shopper.PlaceOrder((1, 1));
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PayWithSavedCard(third, paymentMethodId)).StatusCode);
    }

    [TestMethod]
    public async Task SecondSavedCard_ReusesThePayPalCustomer()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        (await shopper.PostAsJsonAsync("api/payment-methods", new { card = PaymentApi.TestCard })).EnsureSuccessStatusCode();
        (await shopper.PostAsJsonAsync("api/payment-methods", new { card = PaymentApi.TestCard })).EnsureSuccessStatusCode();

        var vaultRequests = _factory.PayPal.Requests.Where(r => r.Uri.AbsolutePath == "/v3/vault/payment-tokens" && r.Method == HttpMethod.Post).ToList();
        Assert.AreEqual(2, vaultRequests.Count);
        Assert.AreEqual(2, (await (await shopper.GetAsync("api/payment-methods")).ReadJson())["paymentMethods"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task OrdersAreInvisibleToOtherShoppers()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var other = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));

        Assert.AreEqual(HttpStatusCode.NotFound, (await other.PayWithCard(orderId)).StatusCode);
        Assert.AreEqual(0, (await (await other.GetAsync("api/my-orders")).ReadJson())["orders"]!.AsArray().Count);
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        (await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil")).EnsureSuccessStatusCode();
        Assert.AreEqual(HttpStatusCode.NotFound, (await other.Refund(orderId, 1m, "steal")).StatusCode);
    }

    [TestMethod]
    public async Task OperatorEndpoints_RequireTheAdministratorRole()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));

        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostEmpty($"api/orders/{orderId}/fulfil")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostEmpty($"api/orders/{orderId}/cancel")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _factory.CreateClient().GetAsync("api/my-orders")).StatusCode);
    }

    [TestMethod]
    public async Task StaleAuthorization_IsReauthorizedBeforeCapture()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        var original = (await (await shopper.PayWithCard(orderId)).ReadJson())["order"]!["payment"]!["authorization"]!["id"]!.GetValue<string>();

        _factory.Clock.Advance(TimeSpan.FromDays(4)); // past PayPal's 3-day honor period

        var fulfilled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");
        Assert.AreEqual(HttpStatusCode.OK, fulfilled.StatusCode, await fulfilled.Content.ReadAsStringAsync());
        var payment = (await fulfilled.ReadJson())["order"]!["payment"]!;
        Assert.AreEqual(1, _factory.PayPal.Reauthorizations);
        Assert.AreEqual(1, payment["authorization"]!["reauthorizationCount"]!.GetValue<int>());
        Assert.AreNotEqual(original, payment["authorization"]!["id"]!.GetValue<string>());
        Assert.AreEqual(original, payment["authorization"]!["originalId"]!.GetValue<string>());
        var captureCall = _factory.PayPal.Requests.Single(r => r.Uri.AbsolutePath.EndsWith("/capture"));
        StringAssert.Contains(captureCall.Uri.AbsolutePath, payment["authorization"]!["id"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task StaleAuthorization_WhenRenewalIsRefused_StillCapturesWhileTheHoldLasts()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        _factory.Clock.Advance(TimeSpan.FromDays(5));
        _factory.PayPal.RejectReauthorize = true;

        var fulfilled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");

        Assert.AreEqual(HttpStatusCode.OK, fulfilled.StatusCode, await fulfilled.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Captures);
    }

    [TestMethod]
    public async Task ExpiredAuthorization_IsReportedActionablyAndTheShopperCanPayAgain()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        _factory.Clock.Advance(TimeSpan.FromDays(30));

        var fulfil = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");

        Assert.AreEqual(HttpStatusCode.Conflict, fulfil.StatusCode);
        var error = await fulfil.ReadJson();
        Assert.AreEqual("AuthorizationNotRenewable", error["error"]!.GetValue<string>());
        StringAssert.Contains(error["message"]!.GetValue<string>(), "pay for it again");
        Assert.AreEqual(0, _factory.PayPal.Captures);

        // The order went back to awaiting payment: a fresh authorization, then fulfilment, works.
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        (await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil")).EnsureSuccessStatusCode();
        Assert.AreEqual(1, _factory.PayPal.Captures);
    }

    [TestMethod]
    public async Task CaptureConnectionLost_IsSettledWithTheSamePayPalRequestId()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();

        var dropped = 0;
        _factory.PayPal.DropConnectionAfterProcessing = r => r.RequestUri!.AbsolutePath.EndsWith("/capture") && dropped++ == 0;

        var fulfilled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");

        Assert.AreEqual(HttpStatusCode.OK, fulfilled.StatusCode, await fulfilled.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Captures, "PayPal must capture exactly once");
        var captureCalls = _factory.PayPal.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/capture")).ToList();
        Assert.AreEqual(2, captureCalls.Count);
        Assert.AreEqual(captureCalls[0].RequestId, captureCalls[1].RequestId);
    }

    [TestMethod]
    public async Task CaptureOutcomeUnknown_IsResumedByRepeatingFulfil()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();

        var dropped = 0;
        _factory.PayPal.DropConnectionAfterProcessing = r => r.RequestUri!.AbsolutePath.EndsWith("/capture") && dropped++ < 2;

        var first = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual("OutcomeUnknown", (await first.ReadJson())["error"]!.GetValue<string>());

        var second = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode, await second.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Captures, "PayPal must capture exactly once");
        Assert.AreEqual(1, _factory.PayPal.Requests.Where(r => r.Uri.AbsolutePath.EndsWith("/capture")).Select(r => r.RequestId).Distinct().Count());
    }

    [TestMethod]
    public async Task RefundConnectionLost_RefundsOnce()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        (await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil")).EnsureSuccessStatusCode();

        var dropped = 0;
        _factory.PayPal.DropConnectionAfterProcessing = r => r.RequestUri!.AbsolutePath.EndsWith("/refund") && dropped++ < 2;
        var first = await shopper.Refund(orderId, 1m, "flaky");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);

        var retried = await shopper.Refund(orderId, 1m, "flaky");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode, await retried.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Refunds);
    }

    private void DropFirst(Func<HttpRequestMessage, bool> match)
    {
        var dropped = 0;
        _factory.PayPal.DropConnectionAfterProcessing = r => match(r) && Interlocked.Increment(ref dropped) == 1;
    }

    [TestMethod]
    public async Task CreateOrderConnectionLost_IsSettledWithoutASecondPayPalOrder()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        DropFirst(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/v2/checkout/orders");

        var paid = await shopper.PayWithCard(orderId);

        Assert.AreEqual(HttpStatusCode.OK, paid.StatusCode, await paid.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.OrdersCreated);
        Assert.AreEqual(1, _factory.PayPal.Authorizations);
    }

    [TestMethod]
    public async Task AuthorizeConnectionLost_IsSettledByReadingTheOrderBack()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        DropFirst(r => r.RequestUri!.AbsolutePath.EndsWith("/authorize"));

        var paid = await shopper.PayWithCard(orderId);

        Assert.AreEqual(HttpStatusCode.OK, paid.StatusCode, await paid.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Authorizations);
        Assert.IsTrue(_factory.PayPal.Requests.Any(r => r.Method == HttpMethod.Get && r.Uri.AbsolutePath.StartsWith("/v2/checkout/orders/")));
    }

    [TestMethod]
    public async Task ReauthorizeConnectionLost_RenewsOnce()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        _factory.Clock.Advance(TimeSpan.FromDays(4));
        DropFirst(r => r.RequestUri!.AbsolutePath.EndsWith("/reauthorize"));

        var fulfilled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/fulfil");

        Assert.AreEqual(HttpStatusCode.OK, fulfilled.StatusCode, await fulfilled.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Reauthorizations);
        Assert.AreEqual(1, _factory.PayPal.Captures);
    }

    [TestMethod]
    public async Task VoidConnectionLost_IsSettledByReadingTheAuthorizationBack()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();
        DropFirst(r => r.RequestUri!.AbsolutePath.EndsWith("/void"));

        var cancelled = await _factory.Admin().PostEmpty($"api/orders/{orderId}/cancel");

        Assert.AreEqual(HttpStatusCode.OK, cancelled.StatusCode, await cancelled.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.Voids);
    }

    [TestMethod]
    public async Task SaveCardConnectionLost_VaultsOnce()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        DropFirst(r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == "/v3/vault/payment-tokens");

        var saved = await shopper.PostAsJsonAsync("api/payment-methods", new { card = PaymentApi.TestCard });

        Assert.AreEqual(HttpStatusCode.Created, saved.StatusCode, await saved.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.TokensCreated);
    }

    [TestMethod]
    public async Task DeleteCardConnectionLost_StillRemovesTheCard()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var id = (await (await shopper.PostAsJsonAsync("api/payment-methods", new { card = PaymentApi.TestCard })).ReadJson())["paymentMethodId"]!.GetValue<int>();
        DropFirst(r => r.Method == HttpMethod.Delete);

        var deleted = await shopper.DeleteAsync($"api/payment-methods/{id}");

        Assert.AreEqual(HttpStatusCode.NoContent, deleted.StatusCode, await deleted.Content.ReadAsStringAsync());
        Assert.AreEqual(1, _factory.PayPal.TokensDeleted);
        Assert.AreEqual(0, (await (await shopper.GetAsync("api/payment-methods")).ReadJson())["paymentMethods"]!.AsArray().Count);
    }

    [TestMethod]
    public async Task PayerActionRequired_IsRefusedWithoutAnApprovalRoundTrip()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));

        var paid = await shopper.PayWithCard(orderId, new { number = FakePayPal.ChallengeCardNumber, expiry = "2030-12", securityCode = "123" });

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, paid.StatusCode);
        Assert.AreEqual("PayerActionRequired", (await paid.ReadJson())["error"]!.GetValue<string>());
        Assert.AreEqual(0, _factory.PayPal.Authorizations);
        var mine = await (await shopper.GetAsync("api/my-orders")).ReadJson();
        Assert.AreEqual("AwaitingPayment", mine["orders"]![0]!["status"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task EveryPayPalCall_IncludingTheTokenRequest_GoesToTheConfiguredBaseUrl()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var orderId = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(orderId)).EnsureSuccessStatusCode();

        var hosts = _factory.PayPal.Requests.Select(r => r.Uri.GetLeftPart(UriPartial.Authority)).Distinct().ToList();
        CollectionAssert.AreEqual(new[] { FakePayPal.BaseUrl }, hosts);
        Assert.IsTrue(_factory.PayPal.Requests.Any(r => r.Uri.AbsolutePath == "/v1/oauth2/token"));
        Assert.IsTrue(_factory.PayPal.Requests.Where(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.StartsWith("/v2/")).All(r => r.RequestId is not null),
            "every PayPal write carries a PayPal-Request-Id");
    }

    [TestMethod]
    public async Task Reconciliation_CoversEveryWindowAndPage_AndShowsBothSidesOfAMismatch()
    {
        var shopper = _factory.ClientFor(PaymentsApiFactory.NewShopper());
        var matchedOrder = await shopper.PlaceOrder((1, 1));
        (await shopper.PayWithCard(matchedOrder)).EnsureSuccessStatusCode();
        var capture = (await (await _factory.Admin().PostEmpty($"api/orders/{matchedOrder}/fulfil")).ReadJson())["order"]!["payment"]!["capture"]!;
        var missingOrder = await shopper.PlaceOrder((2, 1));
        (await shopper.PayWithCard(missingOrder)).EnsureSuccessStatusCode();
        (await _factory.Admin().PostEmpty($"api/orders/{missingOrder}/fulfil")).EnsureSuccessStatusCode();

        var now = _factory.Clock.GetUtcNow();
        _factory.PayPal.LastRefreshed = now.AddMinutes(5);
        _factory.PayPal.Transactions.Add(FakePayPal.Transaction(capture["id"]!.GetValue<string>(), now, Dec(capture["capturedAmount"])));
        _factory.PayPal.Transactions.Add(FakePayPal.Transaction("PAYPAL-ONLY-1", now.AddDays(-40), 99m));
        // Enough unrelated rows to span several pages of 500.
        for (var i = 0; i < 1100; i++)
        {
            _factory.PayPal.Transactions.Add(FakePayPal.Transaction($"OTHER-{i}", now.AddDays(-50).AddMinutes(i), 1m));
        }

        var from = now.AddDays(-60).ToString("o", CultureInfo.InvariantCulture);
        var to = now.AddMinutes(1).ToString("o", CultureInfo.InvariantCulture);
        var response = await _factory.Admin().GetAsync($"api/reconciliation?from={Uri.EscapeDataString(from)}&to={Uri.EscapeDataString(to)}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var report = (await response.ReadJson())["report"]!;

        Assert.IsTrue(report["complete"]!.GetValue<bool>());
        Assert.AreEqual(1102, report["providerTransactionCount"]!.GetValue<int>());
        Assert.IsTrue(_factory.PayPal.SearchCalls.All(c => c.End - c.Start <= TimeSpan.FromDays(31)), "each search stays within PayPal's 31-day limit");
        Assert.IsTrue(_factory.PayPal.SearchCalls.Count(c => c.Page > 1) >= 2, "later pages were fetched");

        // (Other tests' orders share this in-memory database, so assert on this test's orders only.)
        var matched = report["matched"]!.AsArray().Single(m => m!["orderId"]!.GetValue<int>() == matchedOrder)!;
        Assert.AreEqual("transaction_id", matched["matchedOn"]!.GetValue<string>());
        Assert.IsTrue(matched["amountMatches"]!.GetValue<bool>());
        Assert.IsTrue(report["unknownToEshop"]!.AsArray().Any(t => t!["transactionId"]!.GetValue<string>() == "PAYPAL-ONLY-1"));
        var missing = report["missingAtProvider"]!.AsArray().Single(m => m!["orderId"]!.GetValue<int>() == missingOrder)!;
        Assert.AreEqual("capture", missing["kind"]!.GetValue<string>());
        Assert.IsFalse(report["missingAtProvider"]!.AsArray().Any(m => m!["orderId"]!.GetValue<int>() == matchedOrder));
    }

    [TestMethod]
    public async Task Reconciliation_RejectsBadRanges()
    {
        var admin = _factory.Admin();
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.GetAsync("api/reconciliation?from=yesterday&to=2026-01-01T00:00:00Z")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.GetAsync("api/reconciliation?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z")).StatusCode);
    }
}

[TestClass]
public class PayPalStartupValidationTests
{
    [TestMethod]
    public void HostRefusesToStartWithoutACredential()
    {
        using var factory = new PaymentsApiFactory(new Dictionary<string, string?> { ["PayPal:ClientSecret"] = " " });

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => factory.CreateClient());

        StringAssert.Contains(ex.Message, "PayPal:ClientSecret is not configured");
    }
}
