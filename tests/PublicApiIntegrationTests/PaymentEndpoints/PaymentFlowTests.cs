using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

[TestClass]
public class PaymentFlowTests
{
    private static readonly object Card = new { number = "4111111111111111", expiry = "2030-12", securityCode = "123", name = "T" };

    private static (HttpClient User, HttpClient Admin, FakePayPalGateway Gateway) Start()
    {
        var gateway = new FakePayPalGateway();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IPayPalGateway>();
            s.AddSingleton<IPayPalGateway>(gateway);
        }));
        HttpClient With(string token)
        {
            var c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return c;
        }
        return (With(ApiTokenHelper.GetNormalUserToken()), With(ApiTokenHelper.GetAdminUserToken()), gateway);
    }

    private static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<int> PlaceOrder(HttpClient c)
    {
        var r = await c.PostAsJsonAsync("/api/orders", new { items = new[] { new { catalogItemId = 1, quantity = 2 } } });
        Assert.AreEqual(HttpStatusCode.Created, r.StatusCode);
        return (await Json(r)).GetProperty("orderId").GetInt32();
    }

    [TestMethod]
    public async Task PayFulfilAndRefund_MovesMoneyOnceAndNeverBeyondCapture()
    {
        var (user, admin, gw) = Start();
        var id = await PlaceOrder(user);

        Assert.AreEqual(HttpStatusCode.OK, (await user.PostAsJsonAsync($"/api/orders/{id}/pay", new { card = Card })).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await user.PostAsJsonAsync($"/api/orders/{id}/pay", new { card = Card })).StatusCode); // double click
        Assert.AreEqual(1, gw.Calls.Count(c => c == "authorize-card"));
        Assert.AreEqual(39.00m, gw.LastAuthorizedAmount); // catalog price to the cent

        Assert.AreEqual(HttpStatusCode.Forbidden, (await user.PostAsync($"/api/orders/{id}/fulfil", null)).StatusCode);
        var fulfilled = await Json(await admin.PostAsync($"/api/orders/{id}/fulfil", null));
        Assert.AreEqual("Captured", fulfilled.GetProperty("payment").GetProperty("state").GetString());
        Assert.AreEqual(1.50m, fulfilled.GetProperty("payment").GetProperty("capture").GetProperty("payPalFee").GetDecimal());
        await admin.PostAsync($"/api/orders/{id}/fulfil", null);
        Assert.AreEqual(1, gw.Calls.Count(c => c == "capture"));

        var first = await user.PostAsJsonAsync($"/api/orders/{id}/refunds", new { amount = 10.00m, idempotencyKey = "k1" });
        var refundId = (await Json(first)).GetProperty("refundId").GetString();
        var again = await user.PostAsJsonAsync($"/api/orders/{id}/refunds", new { amount = 10.00m, idempotencyKey = "k1" });
        Assert.AreEqual(refundId, (await Json(again)).GetProperty("refundId").GetString());
        Assert.AreEqual(1, gw.Calls.Count(c => c == "refund"));

        Assert.AreEqual(HttpStatusCode.OK, (await user.PostAsJsonAsync($"/api/orders/{id}/refunds", new { amount = 20.00m, idempotencyKey = "k2" })).StatusCode);
        var tooMuch = await user.PostAsJsonAsync($"/api/orders/{id}/refunds", new { amount = 9.01m, idempotencyKey = "k3" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, tooMuch.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await user.PostAsJsonAsync($"/api/orders/{id}/refunds", new { amount = 9.00m, idempotencyKey = "k4" })).StatusCode);

        var mine = await Json(await user.GetAsync("/api/my-orders"));
        Assert.AreEqual("Refunded", mine.EnumerateArray().First(o => o.GetProperty("orderId").GetInt32() == id).GetProperty("payment").GetProperty("state").GetString());
    }

    [TestMethod]
    public async Task Cancel_ReleasesTheHoldAndMovesNoMoney()
    {
        var (user, admin, gw) = Start();
        var id = await PlaceOrder(user);
        await user.PostAsJsonAsync($"/api/orders/{id}/pay", new { card = Card });
        var cancelled = await Json(await admin.PostAsync($"/api/orders/{id}/cancel", null));
        Assert.AreEqual("Cancelled", cancelled.GetProperty("payment").GetProperty("state").GetString());
        Assert.AreEqual(1, gw.Voided.Count);
        Assert.AreEqual(0, gw.Calls.Count(c => c == "capture"));
        Assert.AreEqual(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/orders/{id}/fulfil", null)).StatusCode);
    }

    [TestMethod]
    public async Task SavedCard_IsUsableThenGone_AndOthersCannotSeeIt()
    {
        var (user, admin, gw) = Start();
        var saved = await Json(await user.PostAsJsonAsync("/api/payment-methods", new { card = Card }));
        var pm = saved.GetProperty("paymentMethodId").GetString();
        Assert.AreEqual("1111", saved.GetProperty("lastDigits").GetString());
        Assert.IsFalse(saved.ToString().Contains("4111111111111111"));

        Assert.AreEqual(0, (await Json(await admin.GetAsync("/api/payment-methods"))).GetArrayLength());
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/payment-methods/{pm}")).StatusCode);

        var id = await PlaceOrder(user);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await admin.PostAsJsonAsync($"/api/orders/{id}/pay", new { paymentMethodId = pm })).StatusCode); // not admin's order or card
        Assert.AreEqual(HttpStatusCode.OK, (await user.PostAsJsonAsync($"/api/orders/{id}/pay", new { paymentMethodId = pm })).StatusCode);
        Assert.AreEqual(1, gw.Calls.Count(c => c == "authorize-vault"));

        Assert.AreEqual(HttpStatusCode.NoContent, (await user.DeleteAsync($"/api/payment-methods/{pm}")).StatusCode);
        Assert.AreEqual(0, (await Json(await user.GetAsync("/api/payment-methods"))).GetArrayLength());
        var id2 = await PlaceOrder(user);
        Assert.AreEqual(HttpStatusCode.NotFound, (await user.PostAsJsonAsync($"/api/orders/{id2}/pay", new { paymentMethodId = pm })).StatusCode);
    }

    [TestMethod]
    public async Task Orders_AreInvisibleToOtherShoppers()
    {
        var (user, admin, _) = Start();
        var id = await PlaceOrder(user);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/api/orders/{id}/pay", new { card = Card })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"/api/orders/{id}/refunds", new { idempotencyKey = "x" })).StatusCode);
        Assert.IsFalse((await Json(await admin.GetAsync("/api/my-orders"))).EnumerateArray().Any(o => o.GetProperty("orderId").GetInt32() == id));
    }
}
