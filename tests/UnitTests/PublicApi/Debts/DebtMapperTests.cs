using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Debts;
using SpinwheelApi.Models;
using SpinwheelApi.Models.Enums;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Debts;

public class DebtMapperTests
{
    [Theory]
    [InlineData("CREDIT_CARD_NUMBER", DebtDetailNames.AccountNumber)]
    [InlineData("ACCOUNT_NUMBER", DebtDetailNames.AccountNumber)]
    [InlineData("BILLING_ADDRESS", DebtDetailNames.BillingAddress)]
    [InlineData("CARD_EXPIRATION_DATE", DebtDetailNames.CardExpiry)]
    [InlineData("SOMETHING_ELSE", null)]
    public void MapsSpinwheelFieldNamesToDetailNames(string field, string? expected)
    {
        Assert.Equal(expected, DebtMapper.MapFieldName(field));
    }

    [Fact]
    public void MissingListsFieldErrorsInFeatureTwoOrder()
    {
        var billPayment = new Capability
        {
            Availability = Availability.FieldError,
            FieldErrors =
            [
                new FieldError { Field = "CARD_EXPIRATION_DATE", Error = "NOT_PRESENT" },
                new FieldError { Field = "CREDIT_CARD_NUMBER", Error = "NOT_PRESENT" },
                new FieldError { Field = "UNKNOWN_FIELD", Error = "NOT_PRESENT" },
            ],
        };

        var missing = DebtMapper.MissingDetails(billPayment, "debt-1", logger: null);

        Assert.Equal(new[] { DebtDetailNames.AccountNumber, DebtDetailNames.CardExpiry }, missing);
    }

    [Fact]
    public void FailedAccountNumberVerificationMeansTheAccountNumberIsMissing()
    {
        var billPayment = new Capability
        {
            Availability = Availability.NotSupported,
            Description = Description.AccountNumberVerificationFailed,
        };

        Assert.Equal(new[] { DebtDetailNames.AccountNumber }, DebtMapper.MissingDetails(billPayment, "debt-1", null));
    }

    [Fact]
    public void NothingIsMissingOnASupportedDebt()
    {
        var billPayment = new Capability { Availability = Availability.Supported };

        Assert.Empty(DebtMapper.MissingDetails(billPayment, "debt-1", null));
    }

    [Fact]
    public void RefreshIdIsStablePerUserAndSequence()
    {
        Assert.Equal(SpinwheelGateway.RefreshId("user-a", 1), SpinwheelGateway.RefreshId("user-a", 1));
        Assert.NotEqual(SpinwheelGateway.RefreshId("user-a", 1), SpinwheelGateway.RefreshId("user-a", 2));
        Assert.NotEqual(SpinwheelGateway.RefreshId("user-a", 1), SpinwheelGateway.RefreshId("user-b", 1));
        Assert.True(System.Guid.TryParse(SpinwheelGateway.RefreshId("user-a", 1), out _));
    }
}
