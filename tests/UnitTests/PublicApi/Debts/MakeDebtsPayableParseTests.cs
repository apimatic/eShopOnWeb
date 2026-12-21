using System.Linq;
using System.Text.Json;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Debts;

public class MakeDebtsPayableParseTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void AcceptsAnObjectWithADebtsList()
    {
        var (entries, error) = MakeDebtsPayableEndpoint.Parse(Json(
            """{ "debts": [ { "debtId": "a", "accountNumber": "123456" }, { "debtId": "b", "cardExpiry": "01/2030" } ] }"""));

        Assert.Null(error);
        Assert.Equal(new[] { "a", "b" }, entries!.Select(e => e.DebtId));
        Assert.Equal("123456", entries[0].Details.AccountNumber);
        Assert.Equal("01/2030", entries[1].Details.CardExpiry);
    }

    [Fact]
    public void AcceptsABareArray()
    {
        var (entries, error) = MakeDebtsPayableEndpoint.Parse(Json(
            """[ { "debtId": "a", "billingAddress": { "line1": "1 Main St", "city": "X", "state": "MA", "zip": "01201" } } ]"""));

        Assert.Null(error);
        Assert.Equal("1 Main St", entries!.Single().Details.BillingAddress!.Line1);
    }

    [Theory]
    [InlineData("""{ "debts": [] }""")]
    [InlineData("""{ "debts": [ { "accountNumber": "1" } ] }""")]
    [InlineData("""{ "items": [] }""")]
    [InlineData("""[ 1, 2 ]""")]
    public void RejectsMalformedLists(string json)
    {
        var (entries, error) = MakeDebtsPayableEndpoint.Parse(Json(json));

        Assert.Null(entries);
        Assert.NotNull(error);
    }

    [Fact]
    public void RejectsMoreThanTheLimit()
    {
        var many = string.Join(",", Enumerable.Range(0, MakeDebtsPayableEndpoint.MaxDebts + 1).Select(i => $$"""{ "debtId": "d{{i}}" }"""));

        var (entries, _) = MakeDebtsPayableEndpoint.Parse(Json($"[{many}]"));

        Assert.Null(entries);
    }
}
