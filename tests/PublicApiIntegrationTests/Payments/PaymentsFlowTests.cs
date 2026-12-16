using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentsFlowTests
{
    private const string TestCardNumber = "4111111111111111";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static (HttpClient Client, WebApplicationFactory<Program> Factory) CreateClient(FakePayPalGateway gateway)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureServices(services =>
            {
                var catalogDb = $"Catalog-{Guid.NewGuid():N}";
                var identityDb = $"Identity-{Guid.NewGuid():N}";
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(catalogDb));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(identityDb));
                services.RemoveAll<IPayPalGateway>();
                services.AddSingleton<IPayPalGateway>(gateway);
            });
        });
        return (factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") }), factory);
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? token, object? body = null, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, options: JsonOptions);
        }

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", idempotencyKey);
        }

        return request;
    }

    private static async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpClient client, HttpRequestMessage request)
    {
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    private static T Read<T>(string body)
    {
        return JsonSerializer.Deserialize<T>(body, JsonOptions)!;
    }

    private static async Task<string> LoginAsync(HttpClient client, string username, string password)
    {
        var (status, body) = await SendAsync(client, Request(HttpMethod.Post, "api/authenticate", null, new { username, password }));
        Assert.AreEqual(HttpStatusCode.OK, status, body);
        var response = Read<AuthenticateResponse>(body);
        Assert.IsTrue(response.Result, body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(response.Token), "Authenticate did not return a token.");
        return response.Token;
    }

    private static async Task<int> CreateOrderAsync(HttpClient client, string token, int catalogItemId = 3, int quantity = 1)
    {
        var request = Request(HttpMethod.Post, "api/orders", token, new
        {
            items = new[] { new { catalogItemId, quantity } }
        });
        var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, body);
        var order = Read<OrderResponseDto>(body);
        Assert.IsTrue(order.OrderId > 0);
        return order.OrderId;
    }

    private static object CardBody() => new
    {
        card = new
        {
            name = "Test User",
            number = TestCardNumber,
            expiry = "2030-12",
            securityCode = "123"
        }
    };

    [TestMethod]
    public async Task DirectCardPayFulfilAndRefundsAreIdempotentAndBounded()
    {
        var gateway = new FakePayPalGateway();
        var (client, factory) = CreateClient(gateway);
        using var _ = factory;
        var userToken = await LoginAsync(client, "demouser@microsoft.com", "Pass@word1");
        var adminToken = await LoginAsync(client, "admin@microsoft.com", "Pass@word1");

        var orderId = await CreateOrderAsync(client, userToken);

        var (payStatus, payBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.OK, payStatus, payBody);
        var paid = Read<OrderResponseDto>(payBody);
        Assert.AreEqual("Authorized", paid.PaymentStatus);
        Assert.AreEqual(12.00m, gateway.LastAuthorizeAmount);
        Assert.IsFalse(string.IsNullOrWhiteSpace(paid.Payment.AuthorizationId));

        var (pay2Status, pay2Body) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.OK, pay2Status, pay2Body);
        Assert.AreEqual(paid.Payment.AuthorizationId, Read<OrderResponseDto>(pay2Body).Payment.AuthorizationId);
        Assert.AreEqual(1, gateway.AuthorizeCalls);

        var (fulfilStatus, fulfilBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/fulfil", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, fulfilStatus, fulfilBody);
        var fulfilled = Read<OrderResponseDto>(fulfilBody);
        Assert.AreEqual("Captured", fulfilled.PaymentStatus);
        Assert.AreEqual("Fulfilled", fulfilled.FulfillmentStatus);
        Assert.AreEqual(12.00m, fulfilled.Payment.CapturedAmount);
        Assert.AreEqual(0.80m, fulfilled.Payment.PayPalFee);
        Assert.AreEqual(11.20m, fulfilled.Payment.NetAmount);
        Assert.IsFalse(string.IsNullOrWhiteSpace(fulfilled.Payment.CaptureId));
        Assert.AreEqual(1, gateway.CaptureCalls);

        var (fulfil2Status, fulfil2Body) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/fulfil", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, fulfil2Status, fulfil2Body);
        Assert.AreEqual(fulfilled.Payment.CaptureId, Read<OrderResponseDto>(fulfil2Body).Payment.CaptureId);
        Assert.AreEqual(1, gateway.CaptureCalls);

        var (r1Status, r1Body) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/refunds", userToken, new { amount = 2m, idempotencyKey = "key-1" }));
        Assert.AreEqual(HttpStatusCode.OK, r1Status, r1Body);
        var r1 = Read<RefundOrderResponse>(r1Body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(r1.RefundId));
        Assert.AreEqual(2m, r1.Amount);
        Assert.AreEqual("PartiallyRefunded", r1.PaymentStatus);
        Assert.AreEqual(10m, r1.RefundableAmount);
        Assert.AreEqual(1, gateway.RefundCalls);

        var (r1RepeatStatus, r1RepeatBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/refunds", userToken, new { amount = 2m, idempotencyKey = "key-1" }));
        Assert.AreEqual(HttpStatusCode.OK, r1RepeatStatus, r1RepeatBody);
        Assert.AreEqual(r1.RefundId, Read<RefundOrderResponse>(r1RepeatBody).RefundId);
        Assert.AreEqual(1, gateway.RefundCalls);

        var (r2Status, r2Body) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/refunds", userToken, new { amount = 3m, idempotencyKey = "key-2" }));
        Assert.AreEqual(HttpStatusCode.OK, r2Status, r2Body);
        Assert.AreEqual(3m, Read<RefundOrderResponse>(r2Body).Amount);
        Assert.AreEqual(2, gateway.RefundCalls);

        var (overStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/refunds", userToken, new { amount = 8m, idempotencyKey = "key-over" }));
        Assert.AreEqual(HttpStatusCode.Conflict, overStatus);
        Assert.AreEqual(2, gateway.RefundCalls);

        var (fullStatus, fullBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/refunds", userToken, new { idempotencyKey = "key-full" }));
        Assert.AreEqual(HttpStatusCode.OK, fullStatus, fullBody);
        var full = Read<RefundOrderResponse>(fullBody);
        Assert.AreEqual(7m, full.Amount);
        Assert.AreEqual(0m, full.RefundableAmount);
        Assert.AreEqual("Refunded", full.PaymentStatus);

        var (afterFullStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/refunds", userToken, new { idempotencyKey = "key-after" }));
        Assert.AreEqual(HttpStatusCode.Conflict, afterFullStatus);
    }

    [TestMethod]
    public async Task SavedCardCanBeReusedDeletedAndIsIsolatedPerShopper()
    {
        var gateway = new FakePayPalGateway();
        var (client, factory) = CreateClient(gateway);
        using var _ = factory;
        var userToken = await LoginAsync(client, "demouser@microsoft.com", "Pass@word1");
        var adminToken = await LoginAsync(client, "admin@microsoft.com", "Pass@word1");

        var (saveStatus, saveBody) = await SendAsync(client, Request(HttpMethod.Post, "api/payment-methods", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.Created, saveStatus, saveBody);
        var saved = Read<PaymentMethodDto>(saveBody);
        Assert.IsTrue(saved.PaymentMethodId > 0);
        Assert.AreEqual("1111", saved.Last4);
        Assert.AreEqual("VISA", saved.Brand);
        Assert.IsFalse(saveBody.Contains(TestCardNumber), "Saved-card response must not echo full card details.");
        Assert.AreEqual(1, gateway.TokenCalls);

        var (listStatus, listBody) = await SendAsync(client, Request(HttpMethod.Get, "api/payment-methods", userToken));
        Assert.AreEqual(HttpStatusCode.OK, listStatus, listBody);
        Assert.AreEqual(1, Read<PaymentMethodListResponse>(listBody).PaymentMethods.Count);

        var (adminListStatus, adminListBody) = await SendAsync(client, Request(HttpMethod.Get, "api/payment-methods", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, adminListStatus, adminListBody);
        Assert.AreEqual(0, Read<PaymentMethodListResponse>(adminListBody).PaymentMethods.Count);

        var order1 = await CreateOrderAsync(client, userToken);
        var (pay1Status, pay1Body) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{order1}/pay", userToken, new { paymentMethodId = saved.PaymentMethodId }));
        Assert.AreEqual(HttpStatusCode.OK, pay1Status, pay1Body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(gateway.LastVaultTokenId));
        Assert.AreEqual(gateway.Tokens[0].TokenId, gateway.LastVaultTokenId);

        var order2 = await CreateOrderAsync(client, userToken);
        var (pay2Status, pay2Body) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{order2}/pay", userToken, new { paymentMethodId = saved.PaymentMethodId }));
        Assert.AreEqual(HttpStatusCode.OK, pay2Status, pay2Body);
        Assert.AreEqual(2, gateway.AuthorizeCalls);
        Assert.AreEqual(2, gateway.AuthorizeVaultTokens.Count);
        Assert.AreEqual(gateway.Tokens[0].TokenId, gateway.AuthorizeVaultTokens[1]);

        var (otherDeleteStatus, _) = await SendAsync(client, Request(HttpMethod.Delete, $"api/payment-methods/{saved.PaymentMethodId}", adminToken));
        Assert.AreEqual(HttpStatusCode.NotFound, otherDeleteStatus);

        var (deleteStatus, deleteBody) = await SendAsync(client, Request(HttpMethod.Delete, $"api/payment-methods/{saved.PaymentMethodId}", userToken));
        Assert.AreEqual(HttpStatusCode.OK, deleteStatus, deleteBody);
        Assert.IsTrue(Read<DeletePaymentMethodResponse>(deleteBody).Deleted);
        Assert.AreEqual(1, gateway.DeleteTokenCalls);

        var (list2Status, list2Body) = await SendAsync(client, Request(HttpMethod.Get, "api/payment-methods", userToken));
        Assert.AreEqual(HttpStatusCode.OK, list2Status, list2Body);
        Assert.AreEqual(0, Read<PaymentMethodListResponse>(list2Body).PaymentMethods.Count);

        var order3 = await CreateOrderAsync(client, userToken);
        var (deletedUseStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{order3}/pay", userToken, new { paymentMethodId = saved.PaymentMethodId }));
        Assert.AreEqual(HttpStatusCode.NotFound, deletedUseStatus);
    }

    [TestMethod]
    public async Task CancelVoidsAuthorizationAndFulfilledOrdersCannotBeCancelled()
    {
        var gateway = new FakePayPalGateway();
        var (client, factory) = CreateClient(gateway);
        using var _ = factory;
        var userToken = await LoginAsync(client, "demouser@microsoft.com", "Pass@word1");
        var adminToken = await LoginAsync(client, "admin@microsoft.com", "Pass@word1");

        var orderId = await CreateOrderAsync(client, userToken);
        var (payStatus, payBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.OK, payStatus, payBody);

        var (cancelStatus, cancelBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/cancel", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, cancelStatus, cancelBody);
        var cancelled = Read<OrderResponseDto>(cancelBody);
        Assert.AreEqual("Cancelled", cancelled.PaymentStatus);
        Assert.AreEqual("Cancelled", cancelled.FulfillmentStatus);
        Assert.AreEqual(1, gateway.VoidCalls);

        var (cancel2Status, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/cancel", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, cancel2Status);
        Assert.AreEqual(1, gateway.VoidCalls);

        var (payAfterCancelStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.Conflict, payAfterCancelStatus);

        var fulfilledOrder = await CreateOrderAsync(client, userToken);
        var (payForFulfilStatus, payForFulfilBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{fulfilledOrder}/pay", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.OK, payForFulfilStatus, payForFulfilBody);
        var (fulfilForCancelStatus, fulfilForCancelBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{fulfilledOrder}/fulfil", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, fulfilForCancelStatus, fulfilForCancelBody);

        var (cancelFulfilledStatus, cancelFulfilledBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{fulfilledOrder}/cancel", adminToken));
        Assert.AreEqual(HttpStatusCode.Conflict, cancelFulfilledStatus, cancelFulfilledBody);
    }

    [TestMethod]
    public async Task StaleAuthorizationIsRenewedAndNonRenewableAuthorizationIsActionable()
    {
        var gateway = new FakePayPalGateway { AuthorizationExpiresAt = DateTimeOffset.UtcNow.AddHours(-1) };
        var (client, factory) = CreateClient(gateway);
        using var _ = factory;
        var userToken = await LoginAsync(client, "demouser@microsoft.com", "Pass@word1");
        var adminToken = await LoginAsync(client, "admin@microsoft.com", "Pass@word1");

        var orderId = await CreateOrderAsync(client, userToken);
        await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", userToken, CardBody()));
        var (fulfilStatus, fulfilBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/fulfil", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, fulfilStatus, fulfilBody);
        Assert.AreEqual(1, gateway.ReauthorizeCalls);
        Assert.AreEqual(1, gateway.CaptureCalls);
        Assert.AreEqual("Fulfilled", Read<OrderResponseDto>(fulfilBody).FulfillmentStatus);

        var gateway2 = new FakePayPalGateway
        {
            AuthorizationExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
            ReauthorizeException = new PayPalGatewayException(
                "PayPal rejected ReauthorizePayment: expired",
                "ReauthorizePayment",
                PayPalFailureKind.ProviderRejected,
                422,
                "AUTHORIZATION_EXPIRED",
                "debug")
        };
        var (client2, factory2) = CreateClient(gateway2);
        using var _2 = factory2;
        var order2 = await CreateOrderAsync(client2, userToken);
        await SendAsync(client2, Request(HttpMethod.Post, $"api/orders/{order2}/pay", userToken, CardBody()));
        var (fulfil2Status, fulfil2Body) = await SendAsync(client2, Request(HttpMethod.Post, $"api/orders/{order2}/fulfil", adminToken));
        Assert.AreEqual(HttpStatusCode.Conflict, fulfil2Status, fulfil2Body);
        StringAssert.Contains(fulfil2Body, "no longer be renewed");
        StringAssert.Contains(fulfil2Body, "cancel the order or collect a new payment");
        Assert.AreEqual(0, gateway2.CaptureCalls);
    }

    [TestMethod]
    public async Task ReconciliationReturnsAllPagesMatchesAndFlagsAndIsAdminOnly()
    {
        var gateway = new FakePayPalGateway();
        var (client, factory) = CreateClient(gateway);
        using var _ = factory;
        var userToken = await LoginAsync(client, "demouser@microsoft.com", "Pass@word1");
        var adminToken = await LoginAsync(client, "admin@microsoft.com", "Pass@word1");

        var orderId = await CreateOrderAsync(client, userToken);
        var unmatchedOrderId = await CreateOrderAsync(client, userToken);
        var (payStatus, payBody) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", userToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.OK, payStatus, payBody);
        var paypalOrderId = Read<OrderResponseDto>(payBody).Payment.PayPalOrderId!;

        gateway.SearchResult = new PayPalTransactionSearchResult(
            new List<PayPalTransaction>
            {
                new("TX-1", paypalOrderId, "ORDER", "T0001", "S", DateTimeOffset.UtcNow, 12m, "USD", 0.8m, "INV-1", "eshop-order-1"),
                new("TX-2", "OTHER", "ORDER", "T0001", "S", DateTimeOffset.UtcNow, 5m, "USD", 0.1m, "INV-2", "OTHER")
            },
            2,
            1,
            1,
            false,
            null);

        var (nonAdminStatus, _) = await SendAsync(client, Request(HttpMethod.Get, $"api/reconciliation?from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(1).ToString("O"))}", userToken));
        Assert.AreEqual(HttpStatusCode.Forbidden, nonAdminStatus);

        var (status, body) = await SendAsync(client, Request(HttpMethod.Get, $"api/reconciliation?from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(1).ToString("O"))}", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, status, body);
        var report = Read<ReconciliationResponse>(body);
        Assert.AreEqual(2, report.PaypalTransactions.Count);
        Assert.AreEqual(1, report.Summary.MatchedPaypalTransactionCount);
        Assert.AreEqual(1, report.Summary.UnmatchedPaypalTransactionCount);
        Assert.AreEqual(orderId, report.PaypalTransactions[0].MatchedOrderId);
        Assert.AreEqual("matched", report.PaypalTransactions[0].MatchStatus);
        Assert.AreEqual("unmatched_paypal", report.PaypalTransactions[1].MatchStatus);
        Assert.AreEqual(1, report.UnmatchedPaypalTransactions.Count);
        Assert.AreEqual(1, report.UnmatchedEshopOrders.Count);
        Assert.AreEqual(unmatchedOrderId, report.UnmatchedEshopOrders[0].OrderId);
        Assert.AreEqual(1, report.PagesFetched);
        Assert.IsFalse(report.Truncated);
        Assert.AreEqual(1, gateway.SearchCalls);
    }

    [TestMethod]
    public async Task SecurityIsolatesOrdersAndOperatorEndpoints()
    {
        var gateway = new FakePayPalGateway();
        var (client, factory) = CreateClient(gateway);
        using var _ = factory;
        var userToken = await LoginAsync(client, "demouser@microsoft.com", "Pass@word1");
        var adminToken = await LoginAsync(client, "admin@microsoft.com", "Pass@word1");

        var orderId = await CreateOrderAsync(client, userToken);

        var (fulfilStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/fulfil", userToken));
        Assert.AreEqual(HttpStatusCode.Forbidden, fulfilStatus);

        var (cancelStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/cancel", userToken));
        Assert.AreEqual(HttpStatusCode.Forbidden, cancelStatus);

        var (reconStatus, _) = await SendAsync(client, Request(HttpMethod.Get, "api/reconciliation?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z", userToken));
        Assert.AreEqual(HttpStatusCode.Forbidden, reconStatus);

        var (crossPayStatus, _) = await SendAsync(client, Request(HttpMethod.Post, $"api/orders/{orderId}/pay", adminToken, CardBody()));
        Assert.AreEqual(HttpStatusCode.NotFound, crossPayStatus);

        var (myOrdersStatus, myOrdersBody) = await SendAsync(client, Request(HttpMethod.Get, "api/my-orders", userToken));
        Assert.AreEqual(HttpStatusCode.OK, myOrdersStatus, myOrdersBody);
        Assert.AreEqual(1, Read<MyOrdersResponse>(myOrdersBody).Orders.Count);

        var (adminOrdersStatus, adminOrdersBody) = await SendAsync(client, Request(HttpMethod.Get, "api/my-orders", adminToken));
        Assert.AreEqual(HttpStatusCode.OK, adminOrdersStatus, adminOrdersBody);
        Assert.AreEqual(0, Read<MyOrdersResponse>(adminOrdersBody).Orders.Count);
    }
}
