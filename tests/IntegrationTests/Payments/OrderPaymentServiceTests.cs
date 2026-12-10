#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

/// <summary>
/// The payment flows against a real EF store (in-memory provider) and a fake PayPal. Each "request" gets its own
/// DbContext, as it would in the web host.
/// </summary>
public class OrderPaymentServiceTests
{
    private const string Shopper = "shopper@example.test";
    private const string OtherShopper = "other@example.test";

    private static readonly CardDetails Card = new("4111111111111111", "2030-12", "123", "Test Shopper",
        new BillingAddress("1 Main St", null, "San Jose", "CA", "95131", "US"));

    private readonly DbContextOptions<CatalogContext> _options = new DbContextOptionsBuilder<CatalogContext>()
        .UseInMemoryDatabase("payments-" + Guid.NewGuid())
        .Options;

    private readonly FakePaymentGateway _gateway = new();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public OrderPaymentServiceTests()
    {
        using var db = new CatalogContext(_options);
        db.CatalogItems.Add(new CatalogItem(1, 1, "Sweatshirt", "Sweatshirt", 19.50m, "http://catalogbaseurltobereplaced/1.png"));
        db.CatalogItems.Add(new CatalogItem(1, 1, "T-Shirt", "T-Shirt", 12.00m, "http://catalogbaseurltobereplaced/2.png"));
        db.SaveChanges();
    }

    private OrderPaymentService Service()
    {
        var db = new CatalogContext(_options);
        return new OrderPaymentService(new EfRepository<Order>(db), new EfRepository<OrderPayment>(db), new EfRepository<Buyer>(db),
            new EfRepository<CatalogItem>(db), new UriComposer(new CatalogSettings { CatalogBaseUrl = "http://test" }), _gateway,
            new PaymentClaimStore(_options), new NullAppLogger<OrderPaymentService>(), () => _now);
    }

    private SavedCardService Cards()
    {
        var db = new CatalogContext(_options);
        return new SavedCardService(new EfRepository<Buyer>(db), _gateway, new PaymentClaimStore(_options), new NullAppLogger<SavedCardService>());
    }

    private async Task<int> PlaceOrderAsync(string buyer = Shopper)
    {
        var order = await Service().PlaceOrderAsync(buyer, new List<OrderLine> { new(1, 2), new(2, 1) },
            new Address("1 Main St", "San Jose", "CA", "US", "95131"), CancellationToken.None);
        return order.Id;
    }

    private async Task<int> PaidAndFulfilledOrderAsync()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);
        await Service().FulfilAsync(orderId, CancellationToken.None);
        return orderId;
    }

    [Fact]
    public async Task PayHoldsExactlyTheOrderTotal()
    {
        var orderId = await PlaceOrderAsync();

        var result = await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);

        Assert.Equal(OrderStatus.PaymentAuthorized, result.Order.Status);
        Assert.Equal(PaymentStatus.Authorized, result.Payment!.Status);
        Assert.Equal(51.00m, Assert.Single(_gateway.Authorizations).Amount);
    }

    [Fact]
    public async Task ConcurrentDoubleClickAuthorizesOnlyOnce()
    {
        var orderId = await PlaceOrderAsync();
        _gateway.AuthorizeDelay = TimeSpan.FromMilliseconds(300);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
        {
            try
            {
                return (await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None)).Payment?.Status.ToString();
            }
            catch (PaymentConflictException)
            {
                return "conflict";
            }
        })));

        Assert.Single(_gateway.Authorizations);
        Assert.Contains("Authorized", attempts);
        Assert.Contains("conflict", attempts);
    }

    [Fact]
    public async Task RepeatedPayAfterSuccessDoesNotAuthorizeAgain()
    {
        var orderId = await PlaceOrderAsync();
        var first = await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);

        var second = await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);

        Assert.Single(_gateway.Authorizations);
        Assert.Equal(first.Payment!.AuthorizationId, second.Payment!.AuthorizationId);
    }

    [Fact]
    public async Task ShopperCannotPayAnotherShoppersOrder()
    {
        var orderId = await PlaceOrderAsync(OtherShopper);

        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None));
        Assert.Empty(_gateway.Authorizations);
    }

    [Fact]
    public async Task FulfilCapturesAndRecordsFeeAndNet()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);

        var result = await Service().FulfilAsync(orderId, CancellationToken.None);
        var again = await Service().FulfilAsync(orderId, CancellationToken.None);

        Assert.Equal(OrderStatus.Fulfilled, result.Order.Status);
        Assert.Equal(51.00m, result.Payment!.CapturedAmount);
        Assert.Equal(1.81m, result.Payment.ProviderFee);
        Assert.Equal(49.19m, result.Payment.NetAmount);
        Assert.Single(_gateway.Captures);
        Assert.Equal(result.Payment.CaptureId, again.Payment!.CaptureId);
    }

    [Fact]
    public async Task StaleHoldIsRenewedBeforeCapture()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);
        _now = _now.AddDays(4); // past the three-day honor period

        var result = await Service().FulfilAsync(orderId, CancellationToken.None);

        Assert.Equal(OrderStatus.Fulfilled, result.Order.Status);
        Assert.Single(_gateway.Reauthorizations);
        Assert.Equal(1, result.Payment!.ReauthorizationCount);
        Assert.Equal(result.Payment.AuthorizationId, Assert.Single(_gateway.Captures)); // captured against the renewed hold
    }

    [Fact]
    public async Task HoldTooOldToRenewTellsTheOperatorWhatToDo()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);
        _now = _now.AddDays(30);

        var ex = await Assert.ThrowsAsync<AuthorizationNotRenewableException>(() => Service().FulfilAsync(orderId, CancellationToken.None));

        Assert.Contains("pay again", ex.Message);
        Assert.Contains("No money was taken", ex.Message);
        Assert.Empty(_gateway.Captures);
        var orders = await Service().ListBuyerOrdersAsync(Shopper, CancellationToken.None);
        Assert.Equal(OrderStatus.AwaitingPayment, orders.Single().Order.Status);
        Assert.Equal(PaymentStatus.AuthorizationExpired, orders.Single().Payment!.Status);

        // The shopper can now pay again with a fresh hold.
        _gateway.AuthorizationCreatedAt = _now;
        var repaid = await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);
        Assert.Equal(PaymentStatus.Authorized, repaid.Payment!.Status);
        Assert.Equal(2, _gateway.Authorizations.Count);
        Assert.NotEqual(_gateway.Authorizations.First().RequestId, _gateway.Authorizations.Last().RequestId);
    }

    [Fact]
    public async Task RenewalRefusedByPayPalIsReportedAsNotRenewable()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);
        _now = _now.AddDays(5);
        _gateway.ReauthorizeFailure = FakePaymentGateway.Rejected("Reauthorization is not allowed for this authorization.");

        var ex = await Assert.ThrowsAsync<AuthorizationNotRenewableException>(() => Service().FulfilAsync(orderId, CancellationToken.None));

        Assert.Contains("PayPal refused to renew it", ex.Message);
        Assert.Empty(_gateway.Captures);
    }

    [Fact]
    public async Task UnknownCaptureOutcomeIsSettledByTheNextFulfilWithoutCapturingTwice()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);
        _gateway.NextCaptureFailure = FakePaymentGateway.Unknown();

        await Assert.ThrowsAsync<PaymentProviderException>(() => Service().FulfilAsync(orderId, CancellationToken.None));
        var pending = (await Service().ListBuyerOrdersAsync(Shopper, CancellationToken.None)).Single().Payment!;
        Assert.Equal(PaymentStatus.OutcomeUnknown, pending.Status);
        Assert.Equal(PaymentOperation.Capture, pending.PendingOperation);

        _gateway.CaptureVisibleOnOrder = new CaptureResult("CAP-LANDED", "COMPLETED", 51.00m, "USD", 1.81m, 49.19m);
        var settled = await Service().FulfilAsync(orderId, CancellationToken.None);

        Assert.Equal("CAP-LANDED", settled.Payment!.CaptureId);
        Assert.Equal(OrderStatus.Fulfilled, settled.Order.Status);
        Assert.Single(_gateway.Captures);
    }

    [Fact]
    public async Task CancelReleasesTheHoldAndBlocksFulfilment()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);

        var cancelled = await Service().CancelAsync(orderId, CancellationToken.None);

        Assert.Equal(OrderStatus.Cancelled, cancelled.Order.Status);
        Assert.Equal(PaymentStatus.Voided, cancelled.Payment!.Status);
        Assert.Single(_gateway.Voids);
        await Assert.ThrowsAsync<PaymentConflictException>(() => Service().FulfilAsync(orderId, CancellationToken.None));
        Assert.Empty(_gateway.Captures);
    }

    [Fact]
    public async Task FulfilledOrderCannotBeCancelled()
    {
        var orderId = await PaidAndFulfilledOrderAsync();

        await Assert.ThrowsAsync<PaymentConflictException>(() => Service().CancelAsync(orderId, CancellationToken.None));
        Assert.Empty(_gateway.Voids);
    }

    [Fact]
    public async Task RefundsAreIdempotentPerKeyAndNeverExceedTheCapture()
    {
        var orderId = await PaidAndFulfilledOrderAsync();

        var first = await Service().RefundAsync(Shopper, orderId, 20.00m, "key-a", CancellationToken.None);
        var repeat = await Service().RefundAsync(Shopper, orderId, 20.00m, "key-a", CancellationToken.None);
        var second = await Service().RefundAsync(Shopper, orderId, 20.00m, "key-b", CancellationToken.None);

        Assert.True(first.Created);
        Assert.False(repeat.Created);
        Assert.Equal(first.Refund.ProviderRefundId, repeat.Refund.ProviderRefundId);
        Assert.True(second.Created);
        Assert.Equal(2, _gateway.Refunds.Count);
        Assert.Equal(11.00m, second.Payment.RefundableAmount);
        Assert.Equal(PaymentStatus.PartiallyRefunded, second.Payment.Status);

        await Assert.ThrowsAsync<PaymentValidationException>(() => Service().RefundAsync(Shopper, orderId, 20.00m, "key-c", CancellationToken.None));
        await Assert.ThrowsAsync<PaymentConflictException>(() => Service().RefundAsync(Shopper, orderId, 5.00m, "key-a", CancellationToken.None));

        var rest = await Service().RefundAsync(Shopper, orderId, null, "key-d", CancellationToken.None);
        Assert.Equal(11.00m, rest.Refund.Amount);
        Assert.Equal(PaymentStatus.Refunded, rest.Payment.Status);
        await Assert.ThrowsAsync<PaymentConflictException>(() => Service().RefundAsync(Shopper, orderId, 1.00m, "key-e", CancellationToken.None));
        Assert.Equal(3, _gateway.Refunds.Count);
    }

    [Fact]
    public async Task ConcurrentDistinctRefundsCannotOverRefund()
    {
        var orderId = await PaidAndFulfilledOrderAsync();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
        {
            try
            {
                await Service().RefundAsync(Shopper, orderId, 20.00m, $"race-{i}", CancellationToken.None);
                return true;
            }
            catch (Exception ex) when (ex is PaymentConflictException or PaymentValidationException)
            {
                return false;
            }
        })));

        Assert.True(_gateway.Refunds.Sum(r => r.Amount) <= 51.00m);
        Assert.Equal(outcomes.Count(o => o), _gateway.Refunds.Count);
    }

    [Fact]
    public async Task RefundBeforeFulfilmentIsRefused()
    {
        var orderId = await PlaceOrderAsync();
        await Service().PayAsync(Shopper, orderId, Card, null, CancellationToken.None);

        await Assert.ThrowsAsync<PaymentConflictException>(() => Service().RefundAsync(Shopper, orderId, 5m, "k1", CancellationToken.None));
        Assert.Empty(_gateway.Refunds);
    }

    [Fact]
    public async Task SavedCardBelongsOnlyToItsOwnerAndIsUnusableOnceDeleted()
    {
        var card = await Cards().SaveCardAsync(Shopper, Card, CancellationToken.None);
        Assert.Equal(PaymentMethodStatus.Active, card.Status);
        Assert.Equal("1111", card.Last4);

        Assert.Empty(await Cards().ListCardsAsync(OtherShopper, CancellationToken.None));
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Cards().DeleteCardAsync(OtherShopper, card.Id, CancellationToken.None));
        var othersOrder = await PlaceOrderAsync(OtherShopper);
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service().PayAsync(OtherShopper, othersOrder, null, card.Id, CancellationToken.None));

        var orderId = await PlaceOrderAsync();
        var paid = await Service().PayAsync(Shopper, orderId, null, card.Id, CancellationToken.None);
        Assert.Equal(PaymentStatus.Authorized, paid.Payment!.Status);
        Assert.StartsWith("TOKEN", _gateway.Authorizations.Last().VaultTokenId);
        Assert.Null(_gateway.Authorizations.Last().Card);

        await Cards().DeleteCardAsync(Shopper, card.Id, CancellationToken.None);
        Assert.Empty(await Cards().ListCardsAsync(Shopper, CancellationToken.None));
        Assert.Single(_gateway.VaultDeletes);
        var next = await PlaceOrderAsync();
        await Assert.ThrowsAsync<ResourceNotFoundException>(() => Service().PayAsync(Shopper, next, null, card.Id, CancellationToken.None));
    }

    [Fact]
    public async Task SavedCardIsStoredWithoutCardNumberOrSecurityCode()
    {
        await Cards().SaveCardAsync(Shopper, Card, CancellationToken.None);

        await using var db = new CatalogContext(_options);
        var row = await db.PaymentMethods.SingleAsync();
        var values = db.Entry(row).Properties.Select(p => p.CurrentValue?.ToString() ?? "").ToList();
        Assert.DoesNotContain(values, v => v.Contains("4111111111111111") || v == "123");
    }

    [Fact]
    public async Task InvalidCardIsRefusedBeforeReachingPayPal()
    {
        var orderId = await PlaceOrderAsync();
        var bad = Card with { Number = "4111111111111112" };

        var ex = await Assert.ThrowsAsync<PaymentValidationException>(() => Service().PayAsync(Shopper, orderId, bad, null, CancellationToken.None));

        Assert.DoesNotContain("4111", ex.Message);
        Assert.Empty(_gateway.Authorizations);
    }

    private sealed class NullAppLogger<T> : IAppLogger<T>
    {
        public void LogInformation(string message, params object[] args) { }
        public void LogWarning(string message, params object[] args) { }
    }
}
