using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class DebtModelsTest
{
    // Shapes follow Spinwheel's "Retrieve a User" documentation.
    private const string UserJson = @"{""status"":{""code"":200},""data"":{
      ""creditCards"":[
        {""creditCardId"":""cc1"",""balanceDetails"":{""outstandingBalance"":7000.5},
         ""capabilities"":{""payments"":{""billPayment"":{""availability"":""FIELD_ERROR"",""fieldErrors"":[{""field"":""CREDIT_CARD_NUMBER"",""error"":""NOT_PRESENT""}]}},
                           ""data"":{""realtimeBalance"":{""availability"":""SUPPORTED""}}}},
        {""creditCardId"":""cc2"",""balanceDetails"":{""outstandingBalance"":10},
         ""capabilities"":{""payments"":{""billPayment"":{""availability"":""SUPPORTED""}},
                           ""data"":{""realtimeBalance"":{""availability"":""NOT_SUPPORTED"",""description"":""REFRESH_EXHAUSTED""}}}}],
      ""studentLoans"":[{""studentLoanId"":""sl1"",""balanceDetails"":{""outstandingBalance"":500},""capabilities"":{""data"":{""realtimeBalance"":{""availability"":""SUPPORTED""}}}}],
      ""miscellaneousLiabilities"":[{""miscellaneousLiabilityId"":""m1""}],
      ""homeLoans"":[{""homeLoanId"":""h1""}]}}";

    [TestMethod]
    public void ParsesEveryDebtKindWithPayabilityAndMissingDetails()
    {
        var debts = SpinwheelDebt.ParseUser(JsonNode.Parse(UserJson)!);

        Assert.AreEqual(5, debts.Count);
        var cc1 = debts.Find(d => d.Id == "cc1")!;
        Assert.AreEqual("creditCard", cc1.TypeName);
        Assert.AreEqual(7000.5m, cc1.Balance);
        Assert.IsFalse(cc1.CanBePaid);
        CollectionAssert.AreEqual(new[] { "accountNumber" }, cc1.Missing);
        Assert.IsTrue(cc1.SupportsBalanceRefresh);

        Assert.IsTrue(debts.Find(d => d.Id == "cc2")!.CanBePaid);
        Assert.IsFalse(debts.Find(d => d.Id == "cc2")!.SupportsBalanceRefresh);
        Assert.IsFalse(debts.Find(d => d.Id == "sl1")!.SupportsBalanceRefresh, "only credit cards can be refreshed");
        Assert.AreEqual("other", debts.Find(d => d.Id == "m1")!.TypeName);
        Assert.AreEqual("homeLoan", debts.Find(d => d.Id == "h1")!.TypeName);
    }

    [TestMethod]
    public void RejectsDetailsThatDoNotFitTheDebt()
    {
        var address = new AddressDto { Line1 = "1 Main St", City = "Pittsfield", State = "ma", Zip = "01201" };
        Assert.IsNotNull(DebtDetailsMapper.Validate(DebtKind.CreditCard, new DebtDetails { BillingAddress = address }));
        Assert.IsNotNull(DebtDetailsMapper.Validate(DebtKind.AutoLoan, new DebtDetails { CardExpiry = "03/2028" }));
        Assert.IsNotNull(DebtDetailsMapper.Validate(DebtKind.CreditCard, new DebtDetails { CardExpiry = "13/2028" }));
        Assert.IsNotNull(DebtDetailsMapper.Validate(DebtKind.CreditCard, new DebtDetails { AccountNumber = "12 34" }));
        Assert.IsNotNull(DebtDetailsMapper.Validate(DebtKind.CreditCard, new DebtDetails()));
        Assert.IsNull(DebtDetailsMapper.Validate(DebtKind.StudentLoan, new DebtDetails { BillingAddress = address }));
        Assert.IsNull(DebtDetailsMapper.Validate(DebtKind.CreditCard, new DebtDetails { AccountNumber = "4111111111111111", CardExpiry = "03/2028" }));
    }

    [TestMethod]
    public async Task DebtEndpointsRequireAToken()
    {
        var client = ProgramTest.NewClient;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/debts")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/debts/refresh", null)).StatusCode);
    }
}
