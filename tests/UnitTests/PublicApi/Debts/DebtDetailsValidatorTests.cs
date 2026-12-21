using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.eShopWeb.PublicApi.Debts;
using SpinwheelApi.Models.Enums;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Debts;

public class DebtDetailsValidatorTests
{
    [Fact]
    public void RejectsEmptyDetails()
    {
        var (details, error) = DebtDetailsValidator.Validate(DebtTypes.CreditCard, new DebtDetailsInput());

        Assert.Null(details);
        Assert.Contains("No account details", error);
    }

    [Fact]
    public void SplitsCardExpiryIntoMonthAndYear()
    {
        var (details, error) = DebtDetailsValidator.Validate(DebtTypes.CreditCard,
            new DebtDetailsInput { AccountNumber = "4111 1111-1111 1111", CardExpiry = "07/2031" });

        Assert.Null(error);
        Assert.Equal("4111111111111111", details!.AccountNumber);
        Assert.Equal("07", details.ExpiryMonth);
        Assert.Equal("2031", details.ExpiryYear);
    }

    [Theory]
    [InlineData("13/2030")]
    [InlineData("7/2030")]
    [InlineData("07/30")]
    public void RejectsMalformedCardExpiry(string expiry)
    {
        var (details, error) = DebtDetailsValidator.Validate(DebtTypes.CreditCard, new DebtDetailsInput { CardExpiry = expiry });

        Assert.Null(details);
        Assert.Equal("cardExpiry must be MM/YYYY.", error);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("1234-abcd")]
    public void RejectsCreditCardNumbersThatAreNotAtLeastSixDigits(string number)
    {
        var (details, _) = DebtDetailsValidator.Validate(DebtTypes.CreditCard, new DebtDetailsInput { AccountNumber = number });

        Assert.Null(details);
    }

    [Fact]
    public void CardExpiryOnlyFitsCreditCards()
    {
        var (details, error) = DebtDetailsValidator.Validate(DebtTypes.AutoLoan, new DebtDetailsInput { CardExpiry = "01/2030" });

        Assert.Null(details);
        Assert.Contains("only be saved for a creditCard", error);
    }

    [Fact]
    public void BillingAddressOnlyFitsStudentLoans()
    {
        var (details, error) = DebtDetailsValidator.Validate(DebtTypes.CreditCard,
            new DebtDetailsInput { BillingAddress = ValidAddress() });

        Assert.Null(details);
        Assert.Contains("only be saved for a studentLoan", error);
    }

    [Fact]
    public void BuildsStudentLoanAddressWithZipExtension()
    {
        var (details, error) = DebtDetailsValidator.Validate(DebtTypes.StudentLoan,
            new DebtDetailsInput { AccountNumber = "ABC-123", BillingAddress = ValidAddress() });

        Assert.Null(error);
        Assert.Equal("ABC-123", details!.AccountNumber);
        Assert.Equal("1 Main St", details.BillingAddress!.AddressLine1);
        Assert.Equal(State.Ma, details.BillingAddress.State);
        Assert.Equal("01201", details.BillingAddress.Zip);
        Assert.Equal("3918", details.BillingAddress.ZipExtension);
    }

    [Theory]
    [InlineData("ZZ", "12345")]
    [InlineData("MA", "1234")]
    public void RejectsBadStateOrZip(string state, string zip)
    {
        var address = ValidAddress();
        address.State = state;
        address.Zip = zip;

        var (details, _) = DebtDetailsValidator.Validate(DebtTypes.StudentLoan, new DebtDetailsInput { BillingAddress = address });

        Assert.Null(details);
    }

    [Fact]
    public void AccountNumberFitsEveryOtherDebtType()
    {
        foreach (var type in new[] { DebtTypes.AutoLoan, DebtTypes.HomeLoan, DebtTypes.PersonalLoan, DebtTypes.Other })
        {
            var (details, error) = DebtDetailsValidator.Validate(type, new DebtDetailsInput { AccountNumber = "LN-0042" });
            Assert.Null(error);
            Assert.Equal("LN-0042", details!.AccountNumber);
        }
    }

    private static BillingAddressInput ValidAddress() => new()
    {
        Line1 = "1 Main St",
        City = "Pittsfield",
        State = "ma",
        Zip = "01201-3918",
    };
}
