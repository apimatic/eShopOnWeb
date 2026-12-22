using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.MaxioBilling;

public class SubscriberNameParserTests
{
    [Theory]
    [InlineData("demouser@microsoft.com", "demouser", "demouser")]
    [InlineData("john.doe@contoso.com", "john", "doe")]
    [InlineData("john_doe@contoso.com", "john", "doe")]
    [InlineData("john-doe@contoso.com", "john", "doe")]
    [InlineData("John Doe", "John", "Doe")]
    [InlineData("john.ronald.doe@contoso.com", "john", "doe")]
    [InlineData("admin", "admin", "admin")]
    public void Parse_DerivesDeterministicNames(string userReference, string expectedFirst, string expectedLast)
    {
        var (firstName, lastName) = SubscriberNameParser.Parse(userReference);

        Assert.Equal(expectedFirst, firstName);
        Assert.Equal(expectedLast, lastName);
    }
}