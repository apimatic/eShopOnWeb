using System.Linq;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Payments;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.Payments;

[TestClass]
public class PaymentLogicTests
{
    private static CardDto Card(string number = "4111 1111 1111 1111", string expiry = "12/2030", string cvc = "123", string country = "US") => new()
    {
        Number = number, Expiry = expiry, SecurityCode = cvc, BillingAddress = new BillingAddressDto { CountryCode = country },
    };

    [TestMethod]
    [DataRow("12/2030", "2030-12")]
    [DataRow("01/31", "2031-01")]
    [DataRow("2030-06", "2030-06")]
    public void Expiry_is_normalised_to_year_month(string raw, string expected)
        => Assert.AreEqual(expected, CardValidation.Validate(Card(expiry: raw)).Expiry);

    [TestMethod]
    [DataRow("1234")]
    [DataRow("")]
    public void Short_card_numbers_are_rejected(string number)
        => Assert.AreEqual(422, Assert.ThrowsException<PaymentException>(() => CardValidation.Validate(Card(number: number))).StatusCode);

    [TestMethod]
    public void Card_input_never_prints_the_number()
    {
        var input = CardValidation.Validate(Card());
        Assert.IsFalse(input.ToString().Contains("4111"));
        Assert.IsFalse(Card().ToString().Contains("4111"));
    }

    [TestMethod]
    public void Money_is_formatted_to_the_cent_with_invariant_culture()
        => Assert.AreEqual("47.50", PayPalGateway.FormatMoney(47.5m));

    [TestMethod]
    public async Task Turns_serialises_work_for_one_key()
    {
        var turns = new Turns();
        var running = 0;
        var overlap = false;
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => turns.TakeAsync("k", async () =>
        {
            if (++running > 1) overlap = true;
            await Task.Delay(5);
            running--;
            return 0;
        })));
        Assert.IsFalse(overlap);
    }
}
