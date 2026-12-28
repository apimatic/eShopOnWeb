using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

[TestClass]
public class PaymentEndpointsTest
{
    private static HttpClient ClientFor(string? token)
    {
        var c = ProgramTest.NewClient;
        if (token != null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    [TestMethod]
    public async Task EveryPaymentRouteRequiresAToken()
    {
        var c = ClientFor(null);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/my-orders")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.GetAsync("api/payment-methods")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("api/orders", new { })).StatusCode);
    }

    [TestMethod]
    public async Task OperatorRoutesAreForbiddenForShoppers()
    {
        var c = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsync("api/orders/1/fulfil", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.PostAsync("api/orders/1/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await c.GetAsync("api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z")).StatusCode);
    }

    [TestMethod]
    public async Task PlacedOrderIsPricedFromTheCatalogAndAwaitsPayment()
    {
        var c = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var response = await c.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 1, quantity = 2 } } });
        response.EnsureSuccessStatusCode();
        var order = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.IsTrue(order.GetProperty("orderId").GetInt32() > 0);
        Assert.AreEqual("AwaitingPayment", order.GetProperty("status").GetString());
        Assert.AreEqual(39.00m, order.GetProperty("total").GetDecimal()); // 2 x 19.50 from the seeded catalog

        var mine = JsonDocument.Parse(await c.GetStringAsync("api/my-orders")).RootElement;
        Assert.IsTrue(mine.GetArrayLength() >= 1);
    }

    [TestMethod]
    public async Task OtherShoppersOrderIsNotFound()
    {
        var shopper = ClientFor(ApiTokenHelper.GetNormalUserToken());
        var created = await shopper.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 2, quantity = 1 } } });
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("orderId").GetInt32();

        var other = ClientFor(ApiTokenHelper.GetAdminUserToken()); // a different identity acting as a shopper
        var pay = await other.PostAsJsonAsync($"api/orders/{id}/pay", new { paymentMethodId = "x" });
        Assert.AreEqual(HttpStatusCode.NotFound, pay.StatusCode);
        var refund = await other.PostAsJsonAsync($"api/orders/{id}/refunds", new { idempotencyKey = "k", amount = 1 });
        Assert.AreEqual(HttpStatusCode.NotFound, refund.StatusCode);
    }

    [TestMethod]
    public async Task UnknownCatalogItemAndBadQuantityAreRejected()
    {
        var c = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity,
            (await c.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 99999, quantity = 1 } } })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 1, quantity = 0 } } })).StatusCode);
    }

    [TestMethod]
    public async Task SavingAnExpiredOrMalformedCardIsRejectedBeforePayPalIsCalled()
    {
        var c = ClientFor(ApiTokenHelper.GetNormalUserToken());
        Assert.AreEqual(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("api/payment-methods", new { number = "4111111111111111", expiry = "2001-01" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("api/payment-methods", new { number = "12", expiry = "2035-01" })).StatusCode);
    }
}

[TestClass]
public class PaymentLogicTest
{
    [TestMethod]
    public void CardDtoNormalizesAndNeverPrintsDetails()
    {
        var dto = new CardDto { Number = "4111 1111 1111 1111", Expiry = "12/35", SecurityCode = "123" };
        var input = dto.ToInput();
        Assert.AreEqual("4111111111111111", input.Number);
        Assert.AreEqual("2035-12", input.Expiry);
        Assert.AreEqual("US", input.CountryCode);
        StringAssert.DoesNotMatch(dto.ToString(), new System.Text.RegularExpressions.Regex("4111"));
        StringAssert.DoesNotMatch(input.ToString(), new System.Text.RegularExpressions.Regex("4111|123"));
    }

    [TestMethod]
    public void OptionsValidatorRejectsMissingCredentialsAndNonSandbox()
    {
        var v = new PayPalOptionsValidator();
        Assert.IsTrue(v.Validate(null, new PayPalOptions { ClientId = "a", ClientSecret = "b", Environment = "sandbox", Currency = "USD" }).Succeeded);
        Assert.IsFalse(v.Validate(null, new PayPalOptions { ClientId = "a", ClientSecret = " ", Environment = "Sandbox", Currency = "USD" }).Succeeded);
        Assert.IsFalse(v.Validate(null, new PayPalOptions { ClientId = "a", ClientSecret = "b", Environment = "Live", Currency = "USD" }).Succeeded);
        Assert.IsFalse(v.Validate(null, new PayPalOptions { ClientId = "a", ClientSecret = "b", Environment = "Sandbox", Currency = "US" }).Succeeded);
        Assert.IsFalse(v.Validate(null, new PayPalOptions { ClientId = "a", ClientSecret = "b", Environment = "Sandbox", Currency = "USD", BaseUrl = "nope" }).Succeeded);
    }

    [TestMethod]
    public async Task KeyedLockSerializesAKeyAndForgetsItAfterwards()
    {
        var l = new KeyedLock();
        int inside = 0, max = 0;
        async Task Work()
        {
            using var _ = await l.AcquireAsync("k");
            max = Math.Max(max, System.Threading.Interlocked.Increment(ref inside));
            await Task.Delay(10);
            System.Threading.Interlocked.Decrement(ref inside);
        }
        await Task.WhenAll(Work(), Work(), Work(), Work());
        Assert.AreEqual(1, max);
        var field = typeof(KeyedLock).GetField("_entries", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        Assert.AreEqual(0, ((System.Collections.ICollection)field.GetValue(l)!).Count);
    }
}
