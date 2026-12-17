using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Configuration;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Payments;

public class PaymentServiceTests
{
    private const string BuyerId = "shopper@example.com";
    private const decimal OrderTotal = 17.00m;

    [Fact]
    public async Task Fulfil_RenewsStaleAuthorization_ThenCaptures()
    {
        var (context, service, gateway, orderId) = await CreateSutAsync();
        gateway.AuthorizeOrderAsync(
                Arg.Any<int>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<PayPalCardDetails?>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult
            {
                PayPalOrderId = "PPO-1",
                AuthorizationId = "AUTH-1",
                AuthorizationStatus = "CREATED",
                AuthorizationExpirationTime = DateTimeOffset.UtcNow.AddDays(-1).ToString("O")
            });

        await service.PayAsync(BuyerId, orderId, new PayOrderCommand
        {
            Card = ValidCard()
        }, CancellationToken.None);

        gateway.ReauthorizeAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalReauthorizeResult
            {
                AuthorizationId = "AUTH-2",
                Status = "CREATED",
                ExpirationTime = DateTimeOffset.UtcNow.AddDays(10).ToString("O")
            });
        gateway.CaptureAuthorizationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalCaptureResult
            {
                CaptureId = "CAP-1",
                Status = "COMPLETED",
                CapturedAmount = OrderTotal,
                PayPalFee = 0.93m,
                NetAmount = 16.07m,
                Currency = "USD"
            });

        var result = await service.FulfilAsync(orderId, CancellationToken.None);

        Assert.Equal(OrderPaymentState.Fulfilled.ToString(), result.PaymentState);
        Assert.Equal("CAP-1", result.CaptureId);
        Assert.Equal(OrderTotal, result.CapturedAmount);
        Assert.Equal(0.93m, result.PayPalFee);
        Assert.Equal(16.07m, result.NetAmount);
        await gateway.Received(1).ReauthorizeAsync("PPO-1", "AUTH-1", OrderTotal, "USD", Arg.Any<string>(), Arg.Any<CancellationToken>());
        await gateway.Received(1).CaptureAuthorizationAsync("PPO-1", "AUTH-2", OrderTotal, "USD", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Refund_EnforcesRemainingAmount_AndIsIdempotentPerKey()
    {
        var (context, service, gateway, orderId) = await CreateSutAsync();
        await PayAndCaptureAsync(service, gateway, orderId);
        gateway.RefundCaptureAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => new PayPalRefundResult
            {
                RefundId = "REF-" + ci.ArgAt<string>(5),
                Status = "COMPLETED",
                Amount = ci.ArgAt<decimal>(2),
                Currency = ci.ArgAt<string>(3)
            });

        var first = await service.RefundAsync(BuyerId, orderId, new RefundCommand { IdempotencyKey = "k1", Amount = 5.00m }, CancellationToken.None);
        var repeat = await service.RefundAsync(BuyerId, orderId, new RefundCommand { IdempotencyKey = "k1", Amount = 5.00m }, CancellationToken.None);
        Assert.Equal(first.RefundId, repeat.RefundId);
        Assert.Equal(5.00m, repeat.RefundedAmount);
        await gateway.Received(1).RefundCaptureAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        var second = await service.RefundAsync(BuyerId, orderId, new RefundCommand { IdempotencyKey = "k2", Amount = 3.00m }, CancellationToken.None);
        Assert.Equal("REF-k2", second.RefundId);
        Assert.Equal(8.00m, second.RefundedAmount);
        Assert.Equal(OrderPaymentState.PartiallyRefunded.ToString(), second.PaymentState);

        var over = await Assert.ThrowsAsync<PaymentOperationException>(() =>
            service.RefundAsync(BuyerId, orderId, new RefundCommand { IdempotencyKey = "k3", Amount = 20.00m }, CancellationToken.None));
        Assert.Equal(422, over.StatusCode);

        var full = await service.RefundAsync(BuyerId, orderId, new RefundCommand { IdempotencyKey = "k4" }, CancellationToken.None);
        Assert.Equal(9.00m, full.Amount);
        Assert.Equal(OrderTotal, full.RefundedAmount);
        Assert.Equal(OrderPaymentState.Refunded.ToString(), full.PaymentState);

        var afterFull = await Assert.ThrowsAsync<PaymentOperationException>(() =>
            service.RefundAsync(BuyerId, orderId, new RefundCommand { IdempotencyKey = "k5", Amount = 1.00m }, CancellationToken.None));
        Assert.Equal(422, afterFull.StatusCode);
        await gateway.Received(3).RefundCaptureAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Reconcile_MatchesExactInvoice_AndReportsBothDirections()
    {
        var (context, service, gateway, orderId1) = await CreateSutAsync();
        await PayAndCaptureAsync(service, gateway, orderId1);
        var orderId2 = await CreateSecondOrderAsync(context, service);

        gateway.AuthorizeOrderAsync(
                Arg.Any<int>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<PayPalCardDetails?>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult
            {
                PayPalOrderId = "PPO-2",
                AuthorizationId = "AUTH-ORDER-2",
                AuthorizationStatus = "CREATED"
            });
        await service.PayAsync(BuyerId, orderId2, new PayOrderCommand { Card = ValidCard() }, CancellationToken.None);

        var payment1 = await context.OrderPayments.AsNoTracking().FirstAsync(p => p.OrderId == orderId1);
        gateway.SearchTransactionsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalSearchResult
            {
                IsComplete = true,
                PagesFetched = 1,
                TotalPages = 1,
                TotalItems = 2,
                Transactions = new List<PayPalTransactionDto>
                {
                    new() { TransactionId = "TX1", InvoiceId = payment1.InvoiceId, Status = "S", Amount = OrderTotal, Currency = "USD" },
                    new() { TransactionId = "TX2", InvoiceId = "someone-else", Status = "S", Amount = 1m, Currency = "USD" }
                }
            });

        var report = await service.ReconcileAsync(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), CancellationToken.None);

        Assert.True(report.IsComplete);
        Assert.Single(report.Matched);
        Assert.Equal(orderId1, report.Matched[0].OrderId);
        Assert.Single(report.PayPalOnly);
        Assert.Equal("TX2", report.PayPalOnly[0].TransactionId);
        Assert.Single(report.EshopOnly);
        Assert.Equal(orderId2, report.EshopOnly[0].OrderId);
    }

    [Fact]
    public async Task Pay_UnknownOutcome_MarksClaimUnknown_AndBlocksRetry()
    {
        var (context, service, gateway, orderId) = await CreateSutAsync();
        gateway.AuthorizeOrderAsync(
                Arg.Any<int>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<PayPalCardDetails?>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<PayPalAuthorizationResult>(
                new PaymentOperationException(502, "unknown", outcomeUnknown: true)));

        await Assert.ThrowsAsync<PaymentOperationException>(() =>
            service.PayAsync(BuyerId, orderId, new PayOrderCommand { Card = ValidCard() }, CancellationToken.None));

        var claim = await context.OperationClaims.AsNoTracking().FirstAsync(c => c.Key == $"pay:{orderId}");
        Assert.Equal("Unknown", claim.Status);

        var retry = await Assert.ThrowsAsync<PaymentOperationException>(() =>
            service.PayAsync(BuyerId, orderId, new PayOrderCommand { Card = ValidCard() }, CancellationToken.None));
        Assert.Equal(409, retry.StatusCode);
    }

    private static CardPaymentRequest ValidCard() => new()
    {
        CardNumber = "4111111111111111",
        Expiry = "12/2030",
        SecurityCode = "123",
        CardholderName = "Test Shopper"
    };

    private static async Task<(CatalogContext context, PaymentService service, IPaymentGateway gateway, int orderId)> CreateSutAsync()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        var context = new CatalogContext(options);
        context.CatalogItems.Add(new CatalogItem(1, 1, "desc", "Test Item", 8.50m, "pic"));
        await context.SaveChangesAsync();

        var gateway = Substitute.For<IPaymentGateway>();
        var service = new PaymentService(
            context,
            gateway,
            new PayPalOptions { Currency = "USD" },
            NullLogger<PaymentService>.Instance);

        var created = await service.CreateOrderAsync(BuyerId, new CreateOrderCommand
        {
            Items = new List<OrderItemRequest> { new() { CatalogItemId = 1, Quantity = 2 } }
        }, CancellationToken.None);
        return (context, service, gateway, created.OrderId);
    }

    private static async Task<int> CreateSecondOrderAsync(CatalogContext context, PaymentService service)
    {
        var created = await service.CreateOrderAsync(BuyerId, new CreateOrderCommand
        {
            Items = new List<OrderItemRequest> { new() { CatalogItemId = 1, Quantity = 1 } }
        }, CancellationToken.None);
        return created.OrderId;
    }

    private static async Task PayAndCaptureAsync(PaymentService service, IPaymentGateway gateway, int orderId)
    {
        gateway.AuthorizeOrderAsync(
                Arg.Any<int>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<PayPalCardDetails?>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalAuthorizationResult
            {
                PayPalOrderId = "PPO-1",
                AuthorizationId = "AUTH-1",
                AuthorizationStatus = "CREATED",
                AuthorizationExpirationTime = DateTimeOffset.UtcNow.AddDays(10).ToString("O")
            });
        gateway.CaptureAuthorizationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PayPalCaptureResult
            {
                CaptureId = "CAP-1",
                Status = "COMPLETED",
                CapturedAmount = OrderTotal,
                PayPalFee = 0.93m,
                NetAmount = 16.07m,
                Currency = "USD"
            });

        await service.PayAsync(BuyerId, orderId, new PayOrderCommand { Card = ValidCard() }, CancellationToken.None);
        await service.FulfilAsync(orderId, CancellationToken.None);
    }
}
