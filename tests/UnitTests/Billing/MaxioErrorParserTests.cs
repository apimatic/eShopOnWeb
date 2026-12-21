using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioErrorParserTests
{
    [Fact]
    public void ParsesArrayOfStrings()
    {
        var body = """{"errors": ["Bank routing number: cannot be blank.", "Email: is invalid."]}""";

        var errors = MaxioErrorParser.Parse(body);

        Assert.Equal(new[] { "Bank routing number: cannot be blank.", "Email: is invalid." }, errors);
    }

    [Fact]
    public void ParsesFieldKeyedMapWithSingleString()
    {
        var body = """{"errors": {"customer": "can't be blank"}}""";

        var errors = MaxioErrorParser.Parse(body);

        Assert.Equal(new[] { "customer: can't be blank" }, errors);
    }

    [Fact]
    public void ParsesFieldKeyedMapWithArrays()
    {
        var body = """{"errors": {"interval": ["Recurring Interval: cannot be blank."], "price": ["Price: is not a number.", "Price: must be greater than or equal to 0."]}}""";

        var errors = MaxioErrorParser.Parse(body);

        Assert.Contains("interval: Recurring Interval: cannot be blank.", errors);
        Assert.Contains("price: Price: is not a number.", errors);
        Assert.Contains("price: Price: must be greater than or equal to 0.", errors);
    }

    [Fact]
    public void ReturnsEmptyForEmptyBody()
    {
        Assert.Empty(MaxioErrorParser.Parse(null));
        Assert.Empty(MaxioErrorParser.Parse(""));
        Assert.Empty(MaxioErrorParser.Parse("   "));
    }

    [Fact]
    public void ReturnsEmptyForUnparseableJson()
    {
        Assert.Empty(MaxioErrorParser.Parse("<html>Bad Gateway</html>"));
    }

    [Fact]
    public void ReturnsEmptyWhenNoErrorsProperty()
    {
        Assert.Empty(MaxioErrorParser.Parse("""{"message": "oops"}"""));
    }
}