using Microsoft.eShopWeb.Infrastructure.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSettingsValidatorTests
{
    [Theory]
    [InlineData("key", "my-site", "family", null, null)]
    [InlineData("key", null, "family", "http://localhost:9000/base", null)]
    [InlineData(null, "my-site", "family", null, "Maxio:ApiKey")]
    [InlineData("  ", "my-site", "family", null, "Maxio:ApiKey")]
    [InlineData("key", "", "family", "", "Maxio:Subdomain")]
    [InlineData("key", "https://my-site.example", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "my-site", null, null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", "my-site", "family", "localhost:9000", "Maxio:BaseUrl")]
    public void NamesTheKeyThatIsWrong(string? apiKey, string? subdomain, string? family, string? baseUrl, string? expectedKey)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey, Subdomain = subdomain, ProductFamilyHandle = family, BaseUrl = baseUrl
        });

        Assert.Equal(expectedKey != null, result.Failed);
        if (expectedKey != null)
        {
            Assert.StartsWith(expectedKey, Assert.Single(result.Failures!));
        }
    }
}
