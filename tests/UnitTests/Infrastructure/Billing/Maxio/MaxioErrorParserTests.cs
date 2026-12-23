using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioErrorParserTests
{
    [Fact]
    public void ReadsErrorListResponse()
    {
        var errors = MaxioErrorParser.Parse("""{"errors":["Bank routing number: cannot be blank.","Bank account number: cannot be blank."]}""");

        Assert.Equal(new[] { "Bank routing number: cannot be blank.", "Bank account number: cannot be blank." }, errors);
    }

    [Fact]
    public void ReadsCustomerErrorObject()
    {
        Assert.Equal(new[] { "customer: can't be blank" }, MaxioErrorParser.Parse("""{"errors":{"customer":"can't be blank"}}"""));
    }

    [Fact]
    public void ReadsErrorArrayMap()
    {
        var errors = MaxioErrorParser.Parse("""{"errors":{"email":["is invalid","is taken"],"name":["is blank"]}}""");

        Assert.Equal(new[] { "email: is invalid", "email: is taken", "name: is blank" }, errors);
    }

    [Theory]
    [InlineData("""{"errors":"Something went wrong"}""")]
    [InlineData("""{"error":"Something went wrong"}""")]
    [InlineData("\"Something went wrong\"")]
    public void ReadsSingleStringShapes(string body)
    {
        Assert.Equal(new[] { "Something went wrong" }, MaxioErrorParser.Parse(body));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<html><body>502 Bad Gateway</body></html>")]
    [InlineData("HTTP Basic: Access denied.")]
    [InlineData("{}")]
    [InlineData("[1,2]")]
    public void YieldsNothingForBodiesWithoutDocumentedErrors(string? body)
    {
        Assert.Empty(MaxioErrorParser.Parse(body));
    }
}
