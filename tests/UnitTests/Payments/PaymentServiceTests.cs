using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Payments;

/// <summary>Drives PaymentService against a stubbed PayPal HTTP seam: the paths a sandbox cannot reach (stale authorizations).</summary>
public class PaymentServiceTests
{
    private sealed class StubPayPal : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Requests { get; } = new();
        public Func<HttpRequestMessage, string, (HttpStatusCode, string)?> Override { get; set; } = (_, _) => null;
        public string AuthCreated = "2026-12-20T00:00:00Z";
        public string AuthUpdated = "2026-12-20T00:00:00Z";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            if (!path.Contains("oauth2")) Requests.Add((request.Method, path, body));
            var (status, json) = Override(request, path) ?? Route(request.Method, path);
            return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        private (HttpStatusCode, string) Route(HttpMethod m, string path)
        {
            const string money = "{\"currency_code\":\"USD\",\"value\":\"10.00\"}";
            if (path.Contains("oauth2")) return (HttpStatusCode.OK, "{\"access_token\":\"t\",\"token_type\":\"Bearer\",\"expires_in\":3600}");
            if (path.EndsWith("/reauthorize"))
                return (HttpStatusCode.Created, $"{{\"id\":\"AUTH2\",\"status\":\"CREATED\",\"amount\":{money},\"expiration_time\":\"2027-02-01T00:00:00Z\",\"create_time\":\"2026-12-29T00:00:00Z\",\"update_time\":\"2026-12-29T00:00:00Z\"}}");
            if (path.EndsWith("/capture"))
                return (HttpStatusCode.Created, $"{{\"id\":\"CAP1\",\"status\":\"COMPLETED\",\"amount\":{money},\"final_capture\":true,\"seller_receivable_breakdown\":{{\"gross_amount\":{money},\"paypal_fee\":{{\"currency_code\":\"USD\",\"value\":\"0.59\"}},\"net_amount\":{{\"currency_code\":\"USD\",\"value\":\"9.41\"}}}}}}");
            if (path.Contains("/v2/payments/authorizations/"))
                return (HttpStatusCode.OK, $"{{\"id\":\"AUTH1\",\"status\":\"CREATED\",\"amount\":{money},\"expiration_time\":\"2027-01-18T00:00:00Z\",\"create_time\":\"{AuthCreated}\",\"update_time\":\"{AuthUpdated}\"}}");
            if (path.Contains("/v2/checkout/orders/"))
                return (HttpStatusCode.OK, "{\"id\":\"PPORDER\",\"status\":\"COMPLETED\"}");
            return (HttpStatusCode.NotFound, "{}");
        }
    }

    private static (PaymentService Service, StubPayPal Stub, CatalogContext Db) Build()
    {
        var db = new CatalogContext(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var stub = new StubPayPal();
        var client = new PayPalServerSdkClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan },
            new PayPalServerSdkClientOptions
            {
                Oauth2 = new OAuth2ClientCredentials { ClientId = "id", ClientSecret = "secret" },
                Retry = RetryOptions.Disabled()
            });
        var options = new PayPalOptions { ClientId = "id", ClientSecret = "secret", Environment = "Sandbox", Currency = "USD" };
        var service = new PaymentService(db, new PayPalGateway(client, NullLogger<PayPalGateway>.Instance), new Converge(), options, NullLogger<PaymentService>.Instance);
        return (service, stub, db);
    }

    private static async Task<int> SeedAuthorizedAsync(CatalogContext db, DateTimeOffset paymentCreated)
    {
        var order = new Order("buyer", new Address("1 Main", "Redmond", "WA", "US", "98052"),
            new List<OrderItem> { new(new CatalogItemOrdered(1, "Thing", "http://x/p.png"), 10m, 1) });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        db.OrderPayments.Add(new OrderPayment
        {
            OrderId = order.Id, BuyerId = "buyer", Currency = "USD", Total = 10m, State = PaymentState.Authorized, CreatedAt = paymentCreated,
            PayPalOrderId = "PPORDER", AuthorizationId = "AUTH1", AuthorizationStatus = "CREATED", AuthorizedAmount = 10m
        });
        await db.SaveChangesAsync();
        return order.Id;
    }

    [Fact]
    public async Task Fulfil_RenewsAStaleAuthorizationThenCaptures_RecordingFeeAndNet()
    {
        var (service, stub, db) = Build();
        var id = await SeedAuthorizedAsync(db, DateTimeOffset.UtcNow.AddDays(-9));

        var view = await service.FulfilAsync(id, CancellationToken.None);

        Assert.Equal(new[] { "/v2/payments/authorizations/AUTH1", "/v2/payments/authorizations/AUTH1/reauthorize", "/v2/payments/authorizations/AUTH2/capture" },
            stub.Requests.Where(r => !r.Path.StartsWith("/v2/checkout")).Select(r => r.Path).ToArray());
        Assert.Contains("\"value\":\"10.00\"", stub.Requests.Last().Body);   // captures exactly the order total
        Assert.Equal("Captured", view.Payment.State);
        Assert.Equal("CAP1", view.Payment.CaptureId);
        Assert.Equal(0.59m, view.Payment.PayPalFee);
        Assert.Equal(9.41m, view.Payment.NetAmount);
        Assert.Equal("AUTH2", (await db.OrderPayments.SingleAsync()).AuthorizationId);
    }

    [Fact]
    public async Task Fulfil_FreshAuthorizationIsCapturedWithoutReauthorizing()
    {
        var (service, stub, db) = Build();
        stub.AuthCreated = stub.AuthUpdated = DateTimeOffset.UtcNow.AddHours(-1).ToString("O");
        var id = await SeedAuthorizedAsync(db, DateTimeOffset.UtcNow.AddHours(-1));

        await service.FulfilAsync(id, CancellationToken.None);

        Assert.DoesNotContain(stub.Requests, r => r.Path.EndsWith("/reauthorize"));
        Assert.Contains(stub.Requests, r => r.Path.EndsWith("/AUTH1/capture"));
    }

    [Fact]
    public async Task Fulfil_AnAuthorizationTooOldToRenewSaysSoAndMovesNoMoney()
    {
        var (service, stub, db) = Build();
        var id = await SeedAuthorizedAsync(db, DateTimeOffset.UtcNow.AddDays(-40));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => service.FulfilAsync(id, CancellationToken.None));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("authorization_not_renewable", ex.Code);
        Assert.Contains("cancel", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(stub.Requests, r => r.Path.EndsWith("/capture"));
        Assert.Equal(PaymentState.Authorized, (await db.OrderPayments.SingleAsync()).State);
    }

    [Fact]
    public async Task Fulfil_WhenPayPalRefusesTheRenewal_ReportsItInOperatorTerms()
    {
        var (service, stub, db) = Build();
        stub.Override = (req, path) => path.EndsWith("/reauthorize")
            ? (HttpStatusCode.UnprocessableEntity, "{\"name\":\"UNPROCESSABLE_ENTITY\",\"message\":\"The authorization cannot be reauthorized.\",\"debug_id\":\"dbg1\",\"details\":[{\"issue\":\"REAUTHORIZATION_NOT_ALLOWED\"}]}")
            : null;
        var id = await SeedAuthorizedAsync(db, DateTimeOffset.UtcNow.AddDays(-9));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => service.FulfilAsync(id, CancellationToken.None));

        Assert.Equal("authorization_not_renewable", ex.Code);
        Assert.Contains("AUTH1", ex.Message);
        Assert.Contains("dbg1", ex.Message);
        Assert.DoesNotContain(stub.Requests, r => r.Path.EndsWith("/capture"));
    }

    [Fact]
    public async Task Refund_CannotExceedWhatWasCaptured_AndRepeatedKeyRefundsOnce()
    {
        var (service, stub, db) = Build();
        var id = await SeedAuthorizedAsync(db, DateTimeOffset.UtcNow);
        var p = await db.OrderPayments.SingleAsync();
        p.State = PaymentState.Captured; p.CaptureId = "CAP1"; p.CapturedAmount = 10m;
        await db.SaveChangesAsync();
        stub.Override = (req, path) => path.EndsWith("/refund")
            ? (HttpStatusCode.Created, "{\"id\":\"REF1\",\"status\":\"COMPLETED\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"4.00\"}}")
            : null;

        await service.RefundAsync("buyer", id, 4m, "k1", CancellationToken.None);
        await service.RefundAsync("buyer", id, 4m, "k1", CancellationToken.None);   // same key: no second refund
        Assert.Single(stub.Requests, r => r.Path.EndsWith("/refund"));

        var ex = await Assert.ThrowsAsync<PaymentException>(() => service.RefundAsync("buyer", id, 7m, "k2", CancellationToken.None));
        Assert.Equal("refund_exceeds_captured", ex.Code);
        await Assert.ThrowsAsync<PaymentException>(() => service.RefundAsync("someone-else", id, 1m, "k3", CancellationToken.None));
    }

    [Fact]
    public void Card_IsValidatedWithoutEchoingItsNumber()
    {
        var card = new PaymentCard { Number = "4111 1111 1111 1112", ExpiryMonth = 12, ExpiryYear = DateTime.UtcNow.Year + 3, SecurityCode = "123" };
        var ex = Assert.Throws<PaymentException>(() => card.Validate());
        Assert.DoesNotContain("4111", ex.Message);
        Assert.DoesNotContain("4111", card.ToString());
        card.Number = "4111111111111111";
        card.Validate();
        Assert.Equal("1111", card.Last4);
    }
}
