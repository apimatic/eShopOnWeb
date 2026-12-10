using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class SavedCardAndClaimTests
{
    private readonly PaymentTestHarness _h = new();

    [Fact]
    public async Task ClaimStore_RefusesASecondClaimWithTheSameKey()
    {
        using var db1 = _h.NewContext();
        using var db2 = _h.NewContext();
        var now = _h.Clock.Now;

        var first = await new OperationClaimStore(db1, _h.Clock).TryClaimAsync(new OperationClaim("k", "s", "op", "r1", null, now), CancellationToken.None);
        var second = await new OperationClaimStore(db2, _h.Clock).TryClaimAsync(new OperationClaim("k", "s", "op", "r2", null, now), CancellationToken.None);

        Assert.True(first.Acquired);
        Assert.False(second.Acquired);
        Assert.Equal("r1", second.Claim.RequestId);

        // The refused insert does not linger in the second context.
        await db2.SaveChangesAsync();
    }

    [Fact]
    public async Task ClaimStore_OnlyOneRequestTakesOverAnUnknownClaim()
    {
        var now = _h.Clock.Now;
        using (var db = _h.NewContext())
        {
            var store = new OperationClaimStore(db, _h.Clock);
            var claim = (await store.TryClaimAsync(new OperationClaim("k", "s", "op", "r1", null, now), CancellationToken.None)).Claim;
            await store.MarkUnknownAsync(claim, CancellationToken.None);
        }

        using var dbA = _h.NewContext();
        using var dbB = _h.NewContext();
        var a = await new OperationClaimStore(dbA, _h.Clock).TryClaimAsync(new OperationClaim("k", "s", "op", "x", null, now), CancellationToken.None);
        var b = await new OperationClaimStore(dbB, _h.Clock).TryClaimAsync(new OperationClaim("k", "s", "op", "y", null, now), CancellationToken.None);

        var tookA = await new OperationClaimStore(dbA, _h.Clock).TryTakeOverAsync(a.Claim, CancellationToken.None);
        var tookB = await new OperationClaimStore(dbB, _h.Clock).TryTakeOverAsync(b.Claim, CancellationToken.None);

        Assert.True(tookA);
        Assert.False(tookB);
    }

    [Fact]
    public async Task SavedCard_IsOwnedByTheShopper_UsableToPay_AndUnusableAfterDelete()
    {
        var saved = await _h.Scope().Cards.SaveAsync(PaymentTestHarness.Buyer, PaymentTestHarness.TestCard(), null, CancellationToken.None);
        Assert.True(saved.Created);
        Assert.Equal("1111", saved.PaymentMethod.LastDigits);

        Assert.Single(await _h.Scope().Cards.ListAsync(PaymentTestHarness.Buyer, CancellationToken.None));
        Assert.Empty(await _h.Scope().Cards.ListAsync(PaymentTestHarness.OtherBuyer, CancellationToken.None));

        var notYours = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Cards.DeleteAsync(PaymentTestHarness.OtherBuyer, saved.PaymentMethod.Id, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.NotFound, notYours.Code);

        // Another shopper cannot pay with it.
        var otherOrder = await _h.Scope().Orders.PlaceOrderAsync(PaymentTestHarness.OtherBuyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);
        var stolen = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.OtherBuyer, otherOrder.Id, null, saved.PaymentMethod.Id, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.NotFound, stolen.Code);

        // The owner can.
        var order = await _h.Scope().Orders.PlaceOrderAsync(PaymentTestHarness.Buyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);
        var paid = await _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, order.Id, null, saved.PaymentMethod.Id, CancellationToken.None);
        Assert.Equal(OrderStatus.PaymentAuthorized, paid.Status);
        Assert.Equal(saved.PaymentMethod.Id, paid.Payment!.SavedPaymentMethodId);

        Assert.True(await _h.Scope().Cards.DeleteAsync(PaymentTestHarness.Buyer, saved.PaymentMethod.Id, CancellationToken.None));
        Assert.Empty(await _h.Scope().Cards.ListAsync(PaymentTestHarness.Buyer, CancellationToken.None));

        var next = await _h.Scope().Orders.PlaceOrderAsync(PaymentTestHarness.Buyer, new[] { new OrderLineRequest(1, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);
        var deleted = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Orders.PayAsync(PaymentTestHarness.Buyer, next.Id, null, saved.PaymentMethod.Id, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.NotFound, deleted.Code);
    }

    [Fact]
    public async Task SaveCard_SameIdempotencyKey_ReturnsTheSameCard()
    {
        var a = await _h.Scope().Cards.SaveAsync(PaymentTestHarness.Buyer, PaymentTestHarness.TestCard(), "k1", CancellationToken.None);
        var b = await _h.Scope().Cards.SaveAsync(PaymentTestHarness.Buyer, PaymentTestHarness.TestCard(), "k1", CancellationToken.None);

        Assert.Equal(a.PaymentMethod.Id, b.PaymentMethod.Id);
        Assert.False(b.Created);
        Assert.Single(_h.Gateway.Calls, c => c.StartsWith("save-card:"));
    }

    [Theory]
    [InlineData("4111111111111112", "2030-12", "123")] // Luhn
    [InlineData("4111111111111111", "2020-01", "123")] // expired
    [InlineData("4111111111111111", "12/30", "123")]   // wrong format at service level
    [InlineData("4111111111111111", "2030-12", "12")]  // CVC
    public async Task SaveCard_InvalidCard_IsRejectedBeforePayPal(string number, string expiry, string cvc)
    {
        var ex = await Assert.ThrowsAsync<PaymentException>(() =>
            _h.Scope().Cards.SaveAsync(PaymentTestHarness.Buyer, new CardDetails(number, expiry, cvc, null, null), null, CancellationToken.None));
        Assert.Equal(PaymentErrorCode.Validation, ex.Code);
        Assert.Empty(_h.Gateway.Calls);
    }

    [Fact]
    public void CardDetails_ToString_NeverRevealsTheCard()
    {
        var text = PaymentTestHarness.TestCard().ToString();
        Assert.DoesNotContain("4111111111111111", text);
        Assert.DoesNotContain("123", text.Replace("1111", ""));
    }

    [Fact]
    public async Task Reconciliation_WalksEveryPageAndWindow_AndShowsBothSidesDifferences()
    {
        var order = await _h.PlaceAndPayAsync();
        var fulfilled = await _h.Scope().Orders.FulfilAsync(order.Id, CancellationToken.None);
        var captureId = fulfilled.Payment!.CaptureId!;

        _h.Gateway.SearchPage = page => new ProviderTransactionPage(
            page switch
            {
                1 => new[] { new ProviderTransaction(captureId, "T0006", "S", _h.Clock.Now, 36.50m, "USD", -1.23m, fulfilled.Payment.InvoiceId, null, null) },
                2 => new[] { new ProviderTransaction("UNKNOWN-TX", "T0006", "S", _h.Clock.Now, 99m, "USD", -2m, null, null, null) },
                _ => Array.Empty<ProviderTransaction>(),
            },
            page, 2, _h.Clock.Now.AddHours(1));

        var report = await _h.Scope().Reconciliation.RunAsync(_h.Clock.Now.AddDays(-40), _h.Clock.Now.AddHours(1), CancellationToken.None);

        Assert.True(report.Complete);
        Assert.Contains(report.Lines, l => l.TransactionId == captureId && l.Match == ReconciliationMatch.Matched);
        Assert.Contains(report.Lines, l => l.TransactionId == "UNKNOWN-TX" && l.Match == ReconciliationMatch.MissingInEshop);
        // 40 days = two 31-day windows, each walked to its last page.
        Assert.Equal(4, _h.Gateway.Calls.Count(c => c.StartsWith("search:")));
    }
}
