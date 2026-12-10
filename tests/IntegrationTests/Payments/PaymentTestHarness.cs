using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.PaymentMethodAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using NSubstitute;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public sealed class MutableClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>An in-memory stand-in for PayPal that records every call and its request id.</summary>
public sealed class FakePaymentGateway : IPaymentGateway
{
    private readonly MutableClock _clock;
    private int _seq;

    public FakePaymentGateway(MutableClock clock) => _clock = clock;

    public string Currency => "USD";
    public TimeSpan MaxSearchRange => TimeSpan.FromDays(31);

    public List<string> Calls { get; } = new();
    public Dictionary<string, AuthorizationState> Authorizations { get; } = new();
    public Dictionary<string, object> ResultsByRequestId { get; } = new();

    public Func<AuthorizePaymentCommand, Exception?>? FailAuthorize { get; set; }
    public Func<string, Exception?>? FailReauthorize { get; set; }
    public Func<string, Exception?>? FailCapture { get; set; }
    public Func<string, Exception?>? FailRefund { get; set; }
    public Func<int, ProviderTransactionPage>? SearchPage { get; set; }

    private string NextId(string prefix) => $"{prefix}{Interlocked.Increment(ref _seq):D6}";

    public Task<AuthorizationResult> AuthorizeAsync(AuthorizePaymentCommand command, CancellationToken cancellationToken)
    {
        Calls.Add($"authorize:{command.RequestId}");
        if (FailAuthorize?.Invoke(command) is { } ex) throw ex;
        if (ResultsByRequestId.TryGetValue(command.RequestId, out var earlier)) return Task.FromResult((AuthorizationResult)earlier);

        var authId = NextId("AUTH");
        Authorizations[authId] = new AuthorizationState(authId, "CREATED", command.Amount, command.Currency, _clock.Now, _clock.Now.AddDays(29));
        var result = new AuthorizationResult(NextId("ORDER"), authId, "CREATED", command.Amount, command.Currency,
            _clock.Now, _clock.Now.AddDays(29), "VISA", "1111");
        ResultsByRequestId[command.RequestId] = result;
        return Task.FromResult(result);
    }

    public Task<AuthorizationState> GetAuthorizationAsync(string authorizationId, CancellationToken cancellationToken)
    {
        Calls.Add($"get-authorization:{authorizationId}");
        return Task.FromResult(Authorizations[authorizationId]);
    }

    public Task<AuthorizationState> ReauthorizeAsync(string authorizationId, decimal amount, string currency, string requestId, CancellationToken cancellationToken)
    {
        Calls.Add($"reauthorize:{requestId}");
        if (FailReauthorize?.Invoke(authorizationId) is { } ex) throw ex;
        var newId = NextId("AUTH");
        var state = new AuthorizationState(newId, "CREATED", amount, currency, _clock.Now, _clock.Now.AddDays(29));
        Authorizations[newId] = state;
        return Task.FromResult(state);
    }

    public Task<CaptureResult> CaptureAsync(string authorizationId, decimal amount, string currency, string invoiceId, string requestId, CancellationToken cancellationToken)
    {
        Calls.Add($"capture:{requestId}");
        if (FailCapture?.Invoke(authorizationId) is { } ex) throw ex;
        if (ResultsByRequestId.TryGetValue(requestId, out var earlier)) return Task.FromResult((CaptureResult)earlier);
        var result = new CaptureResult(NextId("CAP"), "COMPLETED", amount, currency, 1.23m, amount - 1.23m, null, _clock.Now);
        Authorizations[authorizationId] = Authorizations[authorizationId] with { Status = "CAPTURED" };
        ResultsByRequestId[requestId] = result;
        return Task.FromResult(result);
    }

    public Task<AuthorizationState> VoidAsync(string authorizationId, string requestId, CancellationToken cancellationToken)
    {
        Calls.Add($"void:{requestId}");
        var state = Authorizations[authorizationId] with { Status = "VOIDED" };
        Authorizations[authorizationId] = state;
        return Task.FromResult(state);
    }

    public Task<RefundResult> RefundAsync(string captureId, decimal amount, string currency, string invoiceId, string requestId, string? noteToPayer, CancellationToken cancellationToken)
    {
        Calls.Add($"refund:{requestId}:{amount}");
        if (FailRefund?.Invoke(requestId) is { } ex) throw ex;
        if (ResultsByRequestId.TryGetValue(requestId, out var earlier)) return Task.FromResult((RefundResult)earlier);
        var result = new RefundResult(NextId("REF"), "COMPLETED", amount, currency, null, _clock.Now);
        ResultsByRequestId[requestId] = result;
        return Task.FromResult(result);
    }

    public Task<SavedCardResult> SaveCardAsync(CardDetails card, string? providerCustomerId, string requestId, CancellationToken cancellationToken)
    {
        Calls.Add($"save-card:{requestId}");
        return Task.FromResult(new SavedCardResult(NextId("TOKEN"), providerCustomerId ?? "CUST1", "VISA", card.LastDigits, card.Expiry));
    }

    public Task DeleteSavedCardAsync(string tokenId, CancellationToken cancellationToken)
    {
        Calls.Add($"delete-card:{tokenId}");
        return Task.CompletedTask;
    }

    public Task<ProviderTransactionPage> SearchTransactionsAsync(DateTimeOffset from, DateTimeOffset to, int page, int pageSize, CancellationToken cancellationToken)
    {
        Calls.Add($"search:{from:O}:{to:O}:{page}");
        return Task.FromResult(SearchPage?.Invoke(page) ?? new ProviderTransactionPage(Array.Empty<ProviderTransaction>(), page, 1, _clock.Now));
    }
}

/// <summary>Real EF in-memory store, real claim store, fake PayPal.</summary>
public sealed class PaymentTestHarness
{
    public const string Buyer = "shopper@example.com";
    public const string OtherBuyer = "other@example.com";

    private readonly DbContextOptions<CatalogContext> _options;

    public PaymentTestHarness()
    {
        _options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase($"payments-{Guid.NewGuid()}")
            .Options;
        Clock = new MutableClock();
        Gateway = new FakePaymentGateway(Clock);

        using var db = NewContext();
        db.CatalogBrands.Add(new CatalogBrand("Brand"));
        db.CatalogTypes.Add(new CatalogType("Type"));
        db.SaveChanges();
        db.CatalogItems.Add(new CatalogItem(1, 1, "Mug", "Mug", 8.50m, "mug.png"));
        db.CatalogItems.Add(new CatalogItem(1, 1, "Shirt", "Shirt", 19.50m, "shirt.png"));
        db.SaveChanges();
    }

    public MutableClock Clock { get; }
    public FakePaymentGateway Gateway { get; }

    public CatalogContext NewContext() => new(_options);

    /// <summary>A fresh scope (context + services), as one HTTP request would get.</summary>
    public (OrderPaymentService Orders, SavedCardService Cards, ReconciliationService Reconciliation, CatalogContext Db) Scope()
    {
        var db = NewContext();
        var uri = Substitute.For<IUriComposer>();
        uri.ComposePicUri(Arg.Any<string>()).Returns(c => c.Arg<string>());
        var claims = new OperationClaimStore(db, Clock);
        var orders = new OrderPaymentService(new EfRepository<Order>(db), new EfRepository<CatalogItem>(db),
            new EfRepository<SavedPaymentMethod>(db), claims, Gateway, uri, Clock, Substitute.For<IAppLogger<OrderPaymentService>>());
        var cards = new SavedCardService(new EfRepository<SavedPaymentMethod>(db), claims, Gateway, Clock,
            Substitute.For<IAppLogger<SavedCardService>>());
        var reconciliation = new ReconciliationService(Gateway, new EfRepository<Order>(db), Clock,
            Substitute.For<IAppLogger<ReconciliationService>>());
        return (orders, cards, reconciliation, db);
    }

    public static CardDetails TestCard() => new("4111111111111111", "2030-12", "123", "Test Shopper", null);

    public async Task<Order> PlaceAndPayAsync(string buyer = Buyer)
    {
        var s = Scope();
        var order = await s.Orders.PlaceOrderAsync(buyer, new[] { new OrderLineRequest(1, 2), new OrderLineRequest(2, 1) },
            new Address("", "", "", "", ""), CancellationToken.None);
        return await Scope().Orders.PayAsync(buyer, order.Id, TestCard(), null, CancellationToken.None);
    }
}
