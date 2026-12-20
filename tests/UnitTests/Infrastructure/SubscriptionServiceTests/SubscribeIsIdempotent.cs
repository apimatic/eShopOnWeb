using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;
using Microsoft.eShopWeb.Infrastructure;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.SubscriptionServiceTests;

public class SubscribeIsIdempotent
{
    private static readonly MaxioProduct Pro = new(1, "eshop-pro", "Pro Plan", null, 29900, 1, "month", false, null);
    private static readonly MaxioProduct Basic = new(2, "basic-plan", "Basic Plan", null, 2900, 1, "month", false, null);

    private static MaxioSubscription Subscription(long id, string handle) => new(
        id, "active", $"eshop-subscription:user-1:{handle}", 77, handle, handle,
        handle == "eshop-pro" ? 29900 : 2900, DateTimeOffset.UtcNow.AddMonths(1), null);

    private static (SubscriptionService Service, IMaxioBillingClient Client) Create(
        Action<IMaxioBillingClient>? configure = null, string databaseName = "")
    {
        var client = Substitute.For<IMaxioBillingClient>();
        client.ListProductsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new[] { Pro, Basic });

        var options = new DbContextOptionsBuilder<SubscriptionContext>()
            .UseInMemoryDatabase(string.IsNullOrEmpty(databaseName) ? Guid.NewGuid().ToString() : databaseName)
            .Options;
        var db = new SubscriptionContext(options);
        var service = new SubscriptionService(client, db,
            Options.Create(new MaxioOptions { ApiKey = "test-key", Subdomain = "test-site", ProductFamilyHandle = "family" }),
            NullLogger<SubscriptionService>.Instance);

        configure?.Invoke(client);
        return (service, client);
    }

    [Fact]
    public async Task RepeatedSubscribeCreatesOnlyOneCustomerAndSubscription()
    {
        var created = Subscription(100, "eshop-pro");
        var (service, client) = Create(c =>
        {
            c.FindCustomerIdByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((long?)null);
            c.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(77L);
            c.FindSubscriptionByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns((MaxioSubscription?)null);
            c.CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>()).Returns(created);
            c.GetSubscriptionAsync(100, Arg.Any<CancellationToken>()).Returns(created);
        });

        var first = await service.SubscribeAsync("user-1", "demo@example.com", "eshop-pro");
        var second = await service.SubscribeAsync("user-1", "demo@example.com", "eshop-pro");

        Assert.Equal(first.MaxioSubscriptionId, second.MaxioSubscriptionId);
        Assert.Equal("active", second.State);
        Assert.NotNull(second.NextBillingAt);
        await client.Received(1).CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await client.Received(1).CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DifferentPlansReuseTheSameMaxioCustomer()
    {
        var pro = Subscription(100, "eshop-pro");
        var basic = Subscription(101, "basic-plan");
        var (service, client) = Create(c =>
        {
            c.FindCustomerIdByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(77L);
            c.CreateSubscriptionAsync(Arg.Any<long>(), "eshop-pro", Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>()).Returns(pro);
            c.CreateSubscriptionAsync(Arg.Any<long>(), "basic-plan", Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>()).Returns(basic);
            c.GetSubscriptionAsync(100, Arg.Any<CancellationToken>()).Returns(pro);
            c.GetSubscriptionAsync(101, Arg.Any<CancellationToken>()).Returns(basic);
        });

        await service.SubscribeAsync("user-1", "demo@example.com", "eshop-pro");
        await service.SubscribeAsync("user-1", "demo@example.com", "basic-plan");

        await client.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default!, default!, default!, default!);
        Assert.Equal(2, (await service.GetSubscriptionsAsync("user-1")).Count);
    }

    [Fact]
    public async Task DuplicateSubmissionIsResolvedByReadingBackTheCustomer()
    {
        var created = Subscription(100, "eshop-pro");
        var lookups = 0;
        var attempts = 0;
        var (service, client) = Create(c =>
        {
            c.FindCustomerIdByReferenceAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(lookups++ == 0 ? (long?)null : 77L));
            c.CreateCustomerAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(_ => attempts++ == 0
                    ? Task.FromException<long>(new MaxioDuplicateSubmissionException("customers.json"))
                    : Task.FromResult(77L));
            c.CreateSubscriptionAsync(Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>()).Returns(created);
        });

        var result = await service.SubscribeAsync("user-1", "demo@example.com", "eshop-pro");

        Assert.Equal(77, result.MaxioCustomerId);
        // One lookup before creation and one read-back after the duplicate response.
        await client.Received(2).FindCustomerIdByReferenceAsync(Arg.Is<string>(r => r.StartsWith("eshop-user:")),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnknownPlanDoesNotCreateAnything()
    {
        var (service, client) = Create();

        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() =>
            service.SubscribeAsync("user-1", "demo@example.com", "not-a-plan"));

        await client.DidNotReceiveWithAnyArgs().CreateCustomerAsync(default!, default!, default!, default!, default!, default!);
        await client.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default!, default!, default!, default!);
    }
}
