using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments.PayPal;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class EfOperationClaimStoreTests
{
    private readonly PaymentTestHost _host = new();

    [Fact]
    public async Task SecondClaimOfTheSameKey_IsRefusedByTheStore()
    {
        var first = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("capture:1", default);
        var second = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("capture:1", default);

        Assert.Equal(ClaimAcquisition.Acquired, first.Acquisition);
        Assert.Equal(ClaimAcquisition.Busy, second.Acquisition);
    }

    [Fact]
    public async Task UnknownClaim_IsTakenOverOnce_CompletedClaimStaysCompleted()
    {
        var store = new EfOperationClaimStore(_host.NewContext(), _host.Time);
        await store.TryAcquireAsync("refund:1:k", default);
        await store.MarkUnknownAsync("refund:1:k", default);

        var takeover = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("refund:1:k", default);
        var meanwhile = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("refund:1:k", default);
        Assert.Equal(ClaimAcquisition.TakenOver, takeover.Acquisition);
        Assert.Equal(ClaimAcquisition.Busy, meanwhile.Acquisition);

        await new EfOperationClaimStore(_host.NewContext(), _host.Time).CompleteAsync("refund:1:k", "42", default);
        var after = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("refund:1:k", default);
        Assert.Equal(ClaimAcquisition.Completed, after.Acquisition);
        Assert.Equal("42", after.Reference);
    }

    [Fact]
    public async Task AbandonedInProgressClaim_CanBeTakenOverAfterItGoesStale()
    {
        await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("void:1", default);
        _host.Time.Now += EfOperationClaimStore.StaleAfter + TimeSpan.FromSeconds(1);

        var takeover = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("void:1", default);

        Assert.Equal(ClaimAcquisition.TakenOver, takeover.Acquisition);
    }

    [Fact]
    public async Task ReleasedClaim_CanBeAcquiredAgain()
    {
        var store = new EfOperationClaimStore(_host.NewContext(), _host.Time);
        await store.TryAcquireAsync("pay:1:1", default);
        await store.ReleaseAsync("pay:1:1", default);

        var again = await new EfOperationClaimStore(_host.NewContext(), _host.Time).TryAcquireAsync("pay:1:1", default);

        Assert.Equal(ClaimAcquisition.Acquired, again.Acquisition);
    }
}

public class SavedCardServiceTests
{
    private readonly PaymentTestHost _host = new();

    [Fact]
    public async Task SavedCard_IsOwnedByItsBuyer_AndUnusableOnceDeleted()
    {
        _host.Gateway.VaultCardAsync(Arg.Any<CardDetails>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayVaultedCard("VAULT1", "CUST1", "VISA", "1111", "2030-12"));

        var (method, created) = await _host.CardService().SaveCardAsync("alice", PaymentTestHost.TestCard, null, "save-1", default);
        var (repeat, createdAgain) = await _host.CardService().SaveCardAsync("alice", PaymentTestHost.TestCard, null, "save-1", default);

        Assert.True(created);
        Assert.False(createdAgain);
        Assert.Equal(method.Id, repeat.Id);
        await _host.Gateway.Received(1).VaultCardAsync(Arg.Any<CardDetails>(), Arg.Any<string?>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(await _host.CardService().ListAsync("bob", default));
        await Assert.ThrowsAsync<PaymentNotFoundException>(() => _host.CardService().DeleteAsync("bob", method.Id, default));

        // Bob cannot pay with Alice's card.
        var bobOrder = await _host.OrderService().CreateOrderAsync("bob", new[] { new OrderLine(1, 1) }, null, default);
        await Assert.ThrowsAsync<PaymentNotFoundException>(() => _host.OrderService().PayAsync("bob", bobOrder.Id, null, method.Id, default));

        Assert.Equal(DeleteCardOutcome.Deleted, await _host.CardService().DeleteAsync("alice", method.Id, default));
        Assert.Empty(await _host.CardService().ListAsync("alice", default));
        var aliceOrder = await _host.OrderService().CreateOrderAsync("alice", new[] { new OrderLine(1, 1) }, null, default);
        await Assert.ThrowsAsync<PaymentNotFoundException>(() => _host.OrderService().PayAsync("alice", aliceOrder.Id, null, method.Id, default));
        await _host.Gateway.Received(1).DeleteVaultedCardAsync("VAULT1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task InvalidCard_IsRejectedBeforePayPal()
    {
        var bad = new CardDetails { Number = "4111111111111112", Expiry = "2030-12", SecurityCode = "123" };

        await Assert.ThrowsAsync<PaymentValidationException>(() => _host.CardService().SaveCardAsync("alice", bad, null, null, default));
        await _host.Gateway.DidNotReceiveWithAnyArgs().VaultCardAsync(default!, default, default!, default!, default);
    }
}

public class ReconciliationServiceTests
{
    [Fact]
    public async Task WalksEveryWindowAndPage_AndSeparatesMatchedUnknownAndMissing()
    {
        var host = new PaymentTestHost();
        var gateway = host.Gateway;
        gateway.MaxSearchWindow.Returns(TimeSpan.FromDays(30));
        gateway.MaxSearchPageSize.Returns(2);

        // One order with a capture eShop knows about, captured inside the range.
        host.Gateway.AuthorizeAsync(Arg.Any<GatewayAuthorizeRequest>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayAuthorizeResult("ORD1", "COMPLETED", GatewayAuthorizationOutcome.Authorized,
                new GatewayAuthorization("AUTH1", "CREATED", 12.50m, "USD", host.Time.Now, null), "VISA", "1111", null));
        host.Gateway.CaptureAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayCapture("CAP-KNOWN", "COMPLETED", 12.50m, "USD", 0.80m, 11.70m, host.Time.Now));
        var order = await host.OrderService().CreateOrderAsync("alice", new[] { new OrderLine(1, 1) }, null, default);
        await host.OrderService().PayAsync("alice", order.Id, PaymentTestHost.TestCard, null, default);
        await host.OrderService().FulfilAsync(order.Id, default);
        var secondOrder = await host.OrderService().CreateOrderAsync("alice", new[] { new OrderLine(1, 1) }, null, default);
        host.Gateway.CaptureAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new GatewayCapture("CAP-NOT-IN-PAYPAL", "COMPLETED", 12.50m, "USD", 0.80m, 11.70m, host.Time.Now));
        await host.OrderService().PayAsync("alice", secondOrder.Id, PaymentTestHost.TestCard, null, default);
        await host.OrderService().FulfilAsync(secondOrder.Id, default);

        var from = host.Time.Now.AddDays(-45);
        var calls = new List<(DateTimeOffset Start, DateTimeOffset End, int Page)>();
        gateway.SearchTransactionsAsync(Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var (start, end, page) = (ci.ArgAt<DateTimeOffset>(0), ci.ArgAt<DateTimeOffset>(1), ci.ArgAt<int>(2));
                calls.Add((start, end, page));
                var firstWindow = start == from;
                var items = (firstWindow, page) switch
                {
                    (true, 1) => new[] { Txn("CAP-KNOWN", 12.50m), Txn("STRANGER-1", 9.99m) },
                    (true, 2) => new[] { Txn("STRANGER-2", 1.00m) },
                    _ => Array.Empty<GatewayTransaction>(),
                };
                return new GatewayTransactionPage(items, page, firstWindow ? 2 : 1, null, null);
            });

        var report = await new ReconciliationService(gateway, new EfRepository<Order>(host.NewContext()), host.Time,
                Substitute.For<IAppLogger<ReconciliationService>>())
            .RunAsync(from, host.Time.Now, default);

        Assert.True(report.IsComplete);
        Assert.Equal(3, calls.Count); // window 1: pages 1-2; window 2: page 1
        Assert.Equal(2, calls.Select(c => c.Start).Distinct().Count());
        Assert.All(calls, c => Assert.True(c.End - c.Start <= TimeSpan.FromDays(30)));
        var matched = Assert.Single(report.Matched);
        Assert.Equal(order.Id, matched.OrderId);
        Assert.True(matched.AmountMatches);
        Assert.Equal(new[] { "STRANGER-1", "STRANGER-2" }, report.UnknownToEShop.Select(t => t.TransactionId).OrderBy(x => x));
        Assert.Equal("CAP-NOT-IN-PAYPAL", Assert.Single(report.MissingFromPayPal).PayPalId);
    }

    private static GatewayTransaction Txn(string id, decimal amount) =>
        new(id, null, null, "T0006", "S", DateTimeOffset.UtcNow, amount, "USD", -0.5m, null, null);
}

public class PayPalSettingsValidatorTests
{
    [Theory]
    [InlineData(null, "s3cr3t-value", "sandbox", "USD", null, false)]
    [InlineData("id", " ", "sandbox", "USD", null, false)]
    [InlineData("id", "secret", "sandbox", "US", null, false)]
    [InlineData("id", "secret", "live", "USD", null, false)]
    [InlineData("id", "secret", "live", "USD", "https://api.example.com", true)]
    [InlineData("id", "secret", "Sandbox", "usd", null, true)]
    [InlineData("id", "secret", "sandbox", "USD", "not a url", false)]
    public void RefusesIncompleteSettings(string? id, string? secret, string? env, string? currency, string? baseUrl, bool valid)
    {
        var result = new PayPalSettingsValidator().Validate(null,
            new PayPalSettings { ClientId = id, ClientSecret = secret, Environment = env, Currency = currency, BaseUrl = baseUrl });

        Assert.Equal(valid, result.Succeeded);
        if (!valid) Assert.DoesNotContain("s3cr3t-value", result.FailureMessage, StringComparison.Ordinal);
    }
}
