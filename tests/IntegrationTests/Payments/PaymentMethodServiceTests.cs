using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Models.Payments;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Payments;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Payments;

public class PaymentMethodServiceTests
{
    [Fact]
    public async Task SaveCard_UnknownOutcome_RetriesWithSameRequestId()
    {
        var options = new DbContextOptionsBuilder<CatalogContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using var context = new CatalogContext(options);
        var gateway = Substitute.For<IPaymentGateway>();
        var calls = 0;
        var requestIds = new System.Collections.Generic.List<string>();
        gateway.CreateCardTokenAsync(
                Arg.Any<CardDetailsInput>(),
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(callInfo =>
            {
                calls++;
                requestIds.Add(callInfo.ArgAt<string>(2));
                if (calls == 1)
                {
                    throw new ApplicationCore.Exceptions.PaymentProviderException(
                        502,
                        "PayPal did not respond; the operation outcome is unknown.",
                        "provider_unreachable",
                        outcomeUnknown: true);
                }

                return new PayPalPaymentTokenResult("TOKEN1", "VISA", "1111", "2030-12", "Test Shopper");
            });

        var service = new PaymentMethodService(context, gateway, NullLogger<PaymentMethodService>.Instance);
        var card = new CardDetailsInput(
            "Test Shopper",
            "4111111111111111",
            "2030-12",
            "123",
            "VISA",
            new CardBillingAddressInput("1 Main St", null, "San Jose", "CA", "95131", "US"));

        var saved = await service.SaveCardAsync("shopper@example.com", card);

        Assert.Equal(2, calls);
        Assert.Single(requestIds.Distinct());
        Assert.Equal("TOKEN1", saved.PayPalPaymentTokenId);
        Assert.Equal("1111", saved.Last4);
    }
}
