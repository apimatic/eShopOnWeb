using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.PaymentEndpoints;

/// <summary>Deterministic PayPal stand-in for API tests (no network).</summary>
public sealed class FakeGateway : IPaymentGateway
{
    private int _seq;
    private string Next(string p) => $"{p}{Interlocked.Increment(ref _seq):D6}";
    public string Currency => "USD";
    public TimeSpan MaxSearchRange => TimeSpan.FromDays(31);
    public List<string> Calls { get; } = new();

    public Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand c, CancellationToken ct)
    {
        Calls.Add("authorize");
        return Task.FromResult(new AuthorizationResult(Next("O"), Next("A"), "CREATED", c.Amount, c.Currency,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(29), "VISA", "1111"));
    }

    public Task<AuthorizationState> GetAuthorizationAsync(string id, CancellationToken ct) =>
        Task.FromResult(new AuthorizationState(id, "CREATED", null, "USD", DateTimeOffset.UtcNow, null));

    public Task<AuthorizationState> ReauthorizeAsync(string id, decimal amount, string currency, string requestId, CancellationToken ct) =>
        Task.FromResult(new AuthorizationState(Next("A"), "CREATED", amount, currency, DateTimeOffset.UtcNow, null));

    public Task<CaptureResult> CaptureAsync(string id, decimal amount, string currency, string invoiceId, string requestId, CancellationToken ct)
    {
        Calls.Add("capture");
        return Task.FromResult(new CaptureResult(Next("C"), "COMPLETED", amount, currency, 1m, amount - 1m, null, DateTimeOffset.UtcNow));
    }

    public Task<AuthorizationState> VoidAsync(string id, string requestId, CancellationToken ct) =>
        Task.FromResult(new AuthorizationState(id, "VOIDED", null, "USD", null, null));

    public Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string invoiceId, string requestId, string? note, CancellationToken ct)
    {
        Calls.Add("refund");
        return Task.FromResult(new RefundResult(Next("R"), "COMPLETED", amount, currency, null, DateTimeOffset.UtcNow));
    }

    public Task<SavedCardResult> SaveCardAsync(CardDetails card, string? customerId, string requestId, CancellationToken ct) =>
        Task.FromResult(new SavedCardResult(Next("T"), "CUST", "VISA", card.LastDigits, card.Expiry));

    public Task DeleteSavedCardAsync(string tokenId, CancellationToken ct) => Task.CompletedTask;

    public Task<ProviderTransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken ct) =>
        Task.FromResult(new ProviderTransactionPage(Array.Empty<ProviderTransaction>(), page, 1, DateTimeOffset.UtcNow));
}

[TestClass]
public class PaymentApiTests
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static readonly FakeGateway Gateway = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly object Card = new
    {
        number = "4111 1111 1111 1111",
        expiry = "2030-12",
        securityCode = "123",
        name = "Test Shopper",
    };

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

    private static string Token(string user, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, user) };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature),
        });
        return handler.WriteToken(token);
    }

    private static HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private static async Task<int> PlaceOrder(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("api/orders", new { items = new[] { new { catalogItemId = 1, quantity = 2 } } });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        return (await Body(response)).GetProperty("orderId").GetInt32();
    }

    [TestMethod]
    public async Task FullFlow_PlacePayFulfilRefund_ReturnsTopLevelIdentifiers()
    {
        var shopper = Client(Token("flow-shopper@example.com"));
        var admin = Client(Token("admin@microsoft.com", "Administrators"));

        var orderId = await PlaceOrder(shopper);

        var pay = await shopper.PostAsJsonAsync($"api/orders/{orderId}/pay", new { card = Card });
        Assert.AreEqual(HttpStatusCode.OK, pay.StatusCode);
        Assert.AreEqual("PaymentAuthorized", (await Body(pay)).GetProperty("order").GetProperty("status").GetString());

        var fulfil = await admin.PostAsync($"api/orders/{orderId}/fulfil", null);
        Assert.AreEqual(HttpStatusCode.OK, fulfil.StatusCode);
        var capture = (await Body(fulfil)).GetProperty("order").GetProperty("payment").GetProperty("capture");
        Assert.AreEqual(1m, capture.GetProperty("payPalFee").GetDecimal());

        var refundRequest = new HttpRequestMessage(HttpMethod.Post, $"api/orders/{orderId}/refunds")
        {
            Content = JsonContent.Create(new { amount = 5.00m }),
        };
        refundRequest.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        var refund = await shopper.SendAsync(refundRequest);
        Assert.AreEqual(HttpStatusCode.Created, refund.StatusCode);
        Assert.IsFalse(string.IsNullOrEmpty((await Body(refund)).GetProperty("refundId").GetString()));

        var mine = await Body(await shopper.GetAsync("api/my-orders"));
        Assert.IsTrue(mine.GetProperty("orders").EnumerateArray().Any(o => o.GetProperty("orderId").GetInt32() == orderId));
    }

    [TestMethod]
    public async Task OperatorActions_RequireTheAdministratorRole()
    {
        var shopper = Client(Token("role-shopper@example.com"));
        var orderId = await PlaceOrder(shopper);

        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync($"api/orders/{orderId}/fulfil", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.PostAsync($"api/orders/{orderId}/cancel", null)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden, (await shopper.GetAsync("api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Client(null).PostAsync("api/orders", JsonContent.Create(new { }))).StatusCode);
    }

    [TestMethod]
    public async Task OneShopper_CannotSeeOrActOnAnothersOrdersOrCards()
    {
        var alice = Client(Token("alice@example.com"));
        var bob = Client(Token("bob@example.com"));

        var orderId = await PlaceOrder(alice);
        var saved = await alice.PostAsJsonAsync("api/payment-methods", new { card = Card });
        Assert.AreEqual(HttpStatusCode.Created, saved.StatusCode);
        var paymentMethodId = (await Body(saved)).GetProperty("paymentMethodId").GetInt32();

        Assert.AreEqual(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync($"api/orders/{orderId}/pay", new { paymentMethodId })).StatusCode);
        var bobsOrder = await PlaceOrder(bob);
        Assert.AreEqual(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync($"api/orders/{bobsOrder}/pay", new { paymentMethodId })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await bob.DeleteAsync($"api/payment-methods/{paymentMethodId}")).StatusCode);
        Assert.AreEqual(0, (await Body(await bob.GetAsync("api/payment-methods"))).GetProperty("paymentMethods").GetArrayLength());
        Assert.IsFalse((await Body(await bob.GetAsync("api/my-orders"))).GetProperty("orders").EnumerateArray()
            .Any(o => o.GetProperty("orderId").GetInt32() == orderId));

        // Alice pays with her saved card, then removes it; it is then gone and unusable.
        Assert.AreEqual(HttpStatusCode.OK, (await alice.PostAsJsonAsync($"api/orders/{orderId}/pay", new { paymentMethodId })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await alice.DeleteAsync($"api/payment-methods/{paymentMethodId}")).StatusCode);
        Assert.AreEqual(0, (await Body(await alice.GetAsync("api/payment-methods"))).GetProperty("paymentMethods").GetArrayLength());
        var another = await PlaceOrder(alice);
        Assert.AreEqual(HttpStatusCode.NotFound, (await alice.PostAsJsonAsync($"api/orders/{another}/pay", new { paymentMethodId })).StatusCode);
    }

    [TestMethod]
    public async Task SavedCardResponse_NeverContainsTheCardNumber()
    {
        var shopper = Client(Token("pan-shopper@example.com"));
        var saved = await shopper.PostAsJsonAsync("api/payment-methods", new { card = Card });
        var text = await saved.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.Created, saved.StatusCode);
        Assert.IsFalse(text.Contains("4111111111111111") || text.Contains("4111 1111"));
        StringAssert.Contains(text, "\"lastDigits\":\"1111\"");
    }

    [TestMethod]
    public async Task Pay_WithBothOrNeitherCardAndSavedCard_IsBadRequest()
    {
        var shopper = Client(Token("bad-shopper@example.com"));
        var orderId = await PlaceOrder(shopper);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync($"api/orders/{orderId}/pay", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync($"api/orders/{orderId}/pay", new { card = Card, paymentMethodId = 1 })).StatusCode);
    }

    [TestMethod]
    public async Task Reconciliation_RequiresIsoDates()
    {
        var admin = Client(Token("admin@microsoft.com", "Administrators"));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.GetAsync("api/reconciliation?from=yesterday&to=today")).StatusCode);
        var ok = await admin.GetAsync("api/reconciliation?from=2026-11-01T00:00:00Z&to=2026-11-05T00:00:00Z");
        Assert.AreEqual(HttpStatusCode.OK, ok.StatusCode);
        Assert.IsTrue((await Body(ok)).GetProperty("complete").GetBoolean());
    }
}
