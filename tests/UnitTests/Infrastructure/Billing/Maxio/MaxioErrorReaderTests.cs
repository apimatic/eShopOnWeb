using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioErrorReaderTests
{
    [Theory]
    // Error-List-Response
    [InlineData("""{"errors":["Bank routing number: cannot be blank.","Bank account number: cannot be blank."]}""", new[] { "Bank routing number: cannot be blank.", "Bank account number: cannot be blank." })]
    // Customer-Error-Response (Customer-Error) / Error-String-Map-Response
    [InlineData("""{"errors":{"customer":"can't be blank"}}""", new[] { "customer: can't be blank" })]
    // Error-Array-Map-Response
    [InlineData("""{"errors":{"email":["is invalid","is too long"]}}""", new[] { "email: is invalid", "email: is too long" })]
    // Single-String-Error-Response
    [InlineData("""{"errors":"something failed"}""", new[] { "something failed" })]
    // Single-Error-Response
    [InlineData("""{"error":"not allowed"}""", new[] { "not allowed" })]
    // listProductsForProductFamily 404: a bare JSON string
    [InlineData("\"A valid product_family_id is required\"", new[] { "A valid product_family_id is required" })]
    public void ReadsEveryErrorModelOfTheSpec(string body, string[] expected)
    {
        Assert.Equal(expected, MaxioErrorReader.Read(body));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("HTTP Basic: Access denied.")]
    [InlineData("<html><body>Not found</body></html>")]
    [InlineData("{\"unrelated\":true}")]
    [InlineData("[1,2,3]")]
    public void YieldsNothingForBodiesThatAreNotASpecErrorModel(string? body)
    {
        Assert.Empty(MaxioErrorReader.Read(body));
    }

    [Fact]
    public void BoundsWhatItPassesOn()
    {
        var huge = "{\"errors\":[" + string.Join(",", Enumerable.Repeat("\"" + new string('x', 5000) + "\"", 100)) + "]}";

        var messages = MaxioErrorReader.Read(huge);

        Assert.True(messages.Count <= 20);
        Assert.All(messages, message => Assert.True(message.Length <= 503));
    }
}
