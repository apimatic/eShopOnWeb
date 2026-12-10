using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Entities.BuyerAggregate;
using Microsoft.eShopWeb.ApplicationCore.Entities.OrderAggregate;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Payments;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Data;
using NSubstitute;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public sealed class MutableTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>An in-memory catalog store shared by several "requests" (one DbContext + services each).</summary>
public sealed class PaymentTestHost
{
    private readonly DbContextOptions<CatalogContext> _options;

    public PaymentTestHost()
    {
        _options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase("payments-" + Guid.NewGuid())
            .Options;
        using var db = new CatalogContext(_options);
        db.CatalogItems.Add(new CatalogItem(1, 1, "mug", "Mug", 12.50m, "mug.png"));
        db.CatalogItems.Add(new CatalogItem(1, 1, "shirt", "Shirt", 19.99m, "shirt.png"));
        db.SaveChanges();
    }

    public IPaymentGateway Gateway { get; } = Substitute.For<IPaymentGateway>();
    public MutableTimeProvider Time { get; } = new();

    public CatalogContext NewContext() => new(_options);

    public OrderPaymentService OrderService(CatalogContext? db = null)
    {
        db ??= NewContext();
        var settings = Substitute.For<IPaymentSettings>();
        settings.Currency.Returns("USD");
        return new OrderPaymentService(new EfRepository<Order>(db), new EfRepository<CatalogItem>(db), new EfRepository<Buyer>(db),
            new EfOperationClaimStore(db, Time), Gateway, settings, new UriComposer(new CatalogSettings()), Time,
            Substitute.For<IAppLogger<OrderPaymentService>>());
    }

    public SavedCardService CardService(CatalogContext? db = null)
    {
        db ??= NewContext();
        return new SavedCardService(new EfRepository<Buyer>(db), new EfOperationClaimStore(db, Time), Gateway, Time,
            Substitute.For<IAppLogger<SavedCardService>>());
    }

    public static CardDetails TestCard => new()
    {
        Number = "4111111111111111",
        Expiry = "2030-12",
        SecurityCode = "123",
        Name = "Test Shopper",
    };
}
