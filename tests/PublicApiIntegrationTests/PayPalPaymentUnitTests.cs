using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.Errors;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.eShopWeb.PublicApi.PayPal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PayPalServerSdk;
using PayPalServerSdk.Core.Authentication.OAuth2.ClientCredentials;
using PayPalServerSdk.Core.Configuration;
using PayPalServerSdk.Servers;

namespace PublicApiIntegrationTests;

[TestClass]
public class PayPalPaymentUnitTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public List<HttpRequestMessage> Requests { get; } = new();

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var response = _responder(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage TokenResponse() =>
        Json(HttpStatusCode.OK, "{\"access_token\":\"test-token\",\"token_type\":\"Bearer\",\"expires_in\":3600}");

    private static PayPalServerSdkClient CreateClient(StubHandler handler)
    {
        var httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var options = new PayPalServerSdkClientOptions
        {
            Oauth2 = new OAuth2ClientCredentials { ClientId = "test-id", ClientSecret = "test-secret" },
            Environment = ServerEnvironment.Sandbox,
            Timeout = TimeSpan.FromSeconds(10),
            Retry = RetryOptions.Disabled(),
            Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance }
        };
        return new PayPalServerSdkClient(httpClient, options);
    }

    private static CatalogContext NewContext()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new CatalogContext(options);
    }

    private static PaymentService NewPaymentService(CatalogContext db, PayPalServerSdkClient client)
    {
        var settings = Options.Create(new PayPalSettings
        {
            ClientId = "test-id",
            ClientSecret = "test-secret",
            Environment = "Sandbox",
            Currency = "USD"
        });
        return new PaymentService(db, client, settings, NullLogger<PaymentService>.Instance);
    }

    private static async Task<int> SeedAuthorizedOrderAsync(CatalogContext db, DateTimeOffset expiresAt)
    {
        var item = new CatalogItem(1, 1, "desc", "Item", 8.50m, "image.png");
        db.CatalogItems.Add(item);
        await db.SaveChangesAsync();

        var ordered = new CatalogItemOrdered(item.Id, item.Name, item.PictureUri);
        var order = new Order("buyer@example.com", new Address("1 Main St", "San Jose", "CA", "US", "95131"),
            new List<OrderItem> { new(ordered, item.Price, 2) });
        db.Orders.Add(order);
        await db.SaveChangesAsync();
        order.MarkAuthorized();

        var payment = new PaymentRecord(order.Id, "buyer@example.com", "USD");
        payment.SetPayPalOrder("ORDER1");
        payment.SetAuthorization("AUTH1", "CREATED", expiresAt);
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return order.Id;
    }

    private static async Task<int> SeedCapturedOrderAsync(CatalogContext db)
    {
        var orderId = await SeedAuthorizedOrderAsync(db, DateTimeOffset.UtcNow.AddDays(10));
        var order = await db.Orders.SingleAsync(o => o.Id == orderId);
        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        order.MarkCaptured();
        payment.SetCapture("CAP1", "COMPLETED", 17.00m, 0.93m, 16.07m);
        await db.SaveChangesAsync();
        return orderId;
    }

    [TestMethod]
    public void CardInputNormalizer_AcceptsCommonFormats_AndKeepsOnlySafeFields()
    {
        var normalized = CardInputNormalizer.Normalize(new CardInput
        {
            Number = "4111 1111 1111 1111",
            Expiry = "12/30",
            Cvv = "123",
            Name = "Test User"
        });

        Assert.AreEqual("4111111111111111", normalized.Number);
        Assert.AreEqual("2030-12", normalized.Expiry);
        Assert.AreEqual("123", normalized.SecurityCode);
        Assert.AreEqual("1111", normalized.Last4);
        Assert.AreEqual("US", normalized.BillingAddress.CountryCode);
    }

    [TestMethod]
    public async Task SavedCard_CreateConnectionFailure_ReportsUnknownAndStoresNothing()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token")) return TokenResponse();
            throw new HttpRequestException("connection reset");
        });
        var db = NewContext();
        var service = new SavedCardService(db, CreateClient(handler), NullLogger<SavedCardService>.Instance);

        await Assert.ThrowsExceptionAsync<AppUnknownOutcomeException>(() => service.SaveAsync("buyer@example.com",
            new SavePaymentMethodRequest
            {
                Card = new CardInput
                {
                    Number = "4111111111111111",
                    Expiry = "12/2030",
                    SecurityCode = "123",
                    Name = "Test User"
                }
            }, CancellationToken.None));

        Assert.AreEqual(0, await db.SavedPaymentMethods.CountAsync());
    }

    [TestMethod]
    public async Task PayOrder_ConnectionFailure_LeavesUnknownClaimAndNoAuthorization()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token")) return TokenResponse();
            throw new HttpRequestException("connection reset");
        });
        var db = NewContext();
        var service = NewPaymentService(db, CreateClient(handler));
        var item = new CatalogItem(1, 1, "desc", "Item", 8.50m, "image.png");
        db.CatalogItems.Add(item);
        await db.SaveChangesAsync();
        var created = await service.CreateOrderAsync("buyer@example.com", new CreateOrderRequest
        {
            Items = new List<CreateOrderItemRequest> { new() { CatalogItemId = item.Id, Quantity = 1 } }
        }, CancellationToken.None);

        await Assert.ThrowsExceptionAsync<AppUnknownOutcomeException>(() => service.PayOrderAsync("buyer@example.com", created.OrderId,
            new PayOrderRequest
            {
                Card = new CardInput
                {
                    Number = "4111111111111111",
                    Expiry = "12/2030",
                    SecurityCode = "123",
                    Name = "Test User"
                }
            }, CancellationToken.None));

        var payment = await db.Payments.SingleAsync(p => p.OrderId == created.OrderId);
        Assert.IsNull(payment.AuthorizationId);
        var claim = await db.PaymentOperationClaims.SingleAsync(c => c.Key == $"pay:{created.OrderId}");
        Assert.AreEqual("Unknown", claim.Status);
    }

    [TestMethod]
    public async Task Fulfil_StaleAuthorization_RenewsThenCaptures()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/oauth2/token")) return TokenResponse();
            if (req.Method == HttpMethod.Get && path.EndsWith("/v2/payments/authorizations/AUTH1"))
                return Json(HttpStatusCode.OK, "{\"status\":\"CREATED\",\"id\":\"AUTH1\",\"expiration_time\":\"2020-01-01T00:00:00Z\"}");
            if (req.Method == HttpMethod.Post && path.EndsWith("/v2/payments/authorizations/AUTH1/reauthorize"))
                return Json(HttpStatusCode.OK, "{\"status\":\"CREATED\",\"id\":\"AUTH2\",\"expiration_time\":\"2030-01-01T00:00:00Z\"}");
            if (req.Method == HttpMethod.Post && path.EndsWith("/v2/payments/authorizations/AUTH2/capture"))
                return Json(HttpStatusCode.OK, "{\"status\":\"COMPLETED\",\"id\":\"CAP1\",\"amount\":{\"currency_code\":\"USD\",\"value\":\"17.00\"},\"seller_receivable_breakdown\":{\"gross_amount\":{\"currency_code\":\"USD\",\"value\":\"17.00\"},\"paypal_fee\":{\"currency_code\":\"USD\",\"value\":\"0.93\"},\"net_amount\":{\"currency_code\":\"USD\",\"value\":\"16.07\"}}}");
            throw new InvalidOperationException($"Unexpected call {req.Method} {path}");
        });
        var db = NewContext();
        var orderId = await SeedAuthorizedOrderAsync(db, DateTimeOffset.UtcNow.AddDays(-1));
        var service = NewPaymentService(db, CreateClient(handler));

        var result = await service.FulfilOrderAsync(orderId, CancellationToken.None);

        Assert.IsTrue(result.Reauthorized);
        Assert.AreEqual("AUTH2", result.AuthorizationId);
        Assert.AreEqual("CAP1", result.CaptureId);
        Assert.AreEqual(17.00m, result.CapturedAmount);
        Assert.AreEqual(0.93m, result.PayPalFee);
        Assert.AreEqual(16.07m, result.NetAmount);
    }

    [TestMethod]
    public async Task Fulfil_NonRenewableStaleAuthorization_ReturnsOperatorActionableConflict()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/oauth2/token")) return TokenResponse();
            if (req.Method == HttpMethod.Get && path.EndsWith("/v2/payments/authorizations/AUTH1"))
                return Json(HttpStatusCode.OK, "{\"status\":\"CREATED\",\"id\":\"AUTH1\",\"expiration_time\":\"2020-01-01T00:00:00Z\"}");
            if (req.Method == HttpMethod.Post && path.EndsWith("/v2/payments/authorizations/AUTH1/reauthorize"))
                return Json(HttpStatusCode.UnprocessableEntity, "{\"name\":\"REAUTHORIZATION_NOT_ALLOWED\",\"message\":\"Authorization can no longer be reauthorized.\",\"debug_id\":\"debug-1\"}");
            throw new InvalidOperationException($"Unexpected call {req.Method} {path}");
        });
        var db = NewContext();
        var orderId = await SeedAuthorizedOrderAsync(db, DateTimeOffset.UtcNow.AddDays(-1));
        var service = NewPaymentService(db, CreateClient(handler));

        var ex = await Assert.ThrowsExceptionAsync<AppConflictException>(() => service.FulfilOrderAsync(orderId, CancellationToken.None));

        Assert.AreEqual("authorization_not_renewable", ex.Code);
        StringAssert.Contains(ex.Message, "cancel this order");
    }

    [TestMethod]
    public async Task Fulfil_CaptureConnectionFailure_LeavesUnknownClaimAndNoCapture()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/v1/oauth2/token")) return TokenResponse();
            if (req.Method == HttpMethod.Get && path.EndsWith("/v2/payments/authorizations/AUTH1"))
                return Json(HttpStatusCode.OK, "{\"status\":\"CREATED\",\"id\":\"AUTH1\",\"expiration_time\":\"2030-01-01T00:00:00Z\"}");
            throw new HttpRequestException("connection reset");
        });
        var db = NewContext();
        var orderId = await SeedAuthorizedOrderAsync(db, DateTimeOffset.UtcNow.AddDays(10));
        var service = NewPaymentService(db, CreateClient(handler));

        await Assert.ThrowsExceptionAsync<AppUnknownOutcomeException>(() => service.FulfilOrderAsync(orderId, CancellationToken.None));

        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.IsNull(payment.CaptureId);
        var claim = await db.PaymentOperationClaims.SingleAsync(c => c.Key == $"fulfil:{orderId}");
        Assert.AreEqual("Unknown", claim.Status);
    }

    [TestMethod]
    public async Task Cancel_ConnectionFailure_LeavesUnknownClaimAndAuthorizationIntact()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token")) return TokenResponse();
            throw new HttpRequestException("connection reset");
        });
        var db = NewContext();
        var orderId = await SeedAuthorizedOrderAsync(db, DateTimeOffset.UtcNow.AddDays(10));
        var service = NewPaymentService(db, CreateClient(handler));

        await Assert.ThrowsExceptionAsync<AppUnknownOutcomeException>(() => service.CancelOrderAsync(orderId, CancellationToken.None));

        var order = await db.Orders.SingleAsync(o => o.Id == orderId);
        Assert.AreEqual(PaymentState.Authorized, order.PaymentState);
        var claim = await db.PaymentOperationClaims.SingleAsync(c => c.Key == $"cancel:{orderId}");
        Assert.AreEqual("Unknown", claim.Status);
    }

    [TestMethod]
    public async Task Refund_ConnectionFailure_LeavesUnknownClaimAndNoRefundRecord()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/v1/oauth2/token")) return TokenResponse();
            throw new HttpRequestException("connection reset");
        });
        var db = NewContext();
        var orderId = await SeedCapturedOrderAsync(db);
        var service = NewPaymentService(db, CreateClient(handler));

        await Assert.ThrowsExceptionAsync<AppUnknownOutcomeException>(() =>
            service.RefundOrderAsync("buyer@example.com", orderId, new RefundOrderRequest { Amount = 1.00m }, "key-1", CancellationToken.None));

        Assert.AreEqual(0, await db.Refunds.CountAsync());
        var claim = await db.PaymentOperationClaims.SingleAsync(c => c.Key == $"refund:{orderId}:key-1");
        Assert.AreEqual("Unknown", claim.Status);
    }
}
