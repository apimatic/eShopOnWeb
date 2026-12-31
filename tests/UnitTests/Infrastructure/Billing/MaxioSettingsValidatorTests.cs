using Microsoft.eShopWeb.Infrastructure.Billing;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSettingsValidatorTests
{
    [Theory]
    [InlineData("key", "site", "family", null, null)]
    [InlineData("key", null, "family", "https://maxio.example/api", null)]
    [InlineData(" ", "site", "family", null, "Maxio:ApiKey")]
    [InlineData("key", "", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "https://site.example", "family", null, "Maxio:Subdomain")]
    [InlineData("key", "site", null, null, "Maxio:ProductFamilyHandle")]
    [InlineData("key", "site", "family", "not-a-url", "Maxio:BaseUrl")]
    public void NamesTheOffendingKey(string? apiKey, string? subdomain, string? family, string? baseUrl, string? offendingKey)
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings
        {
            ApiKey = apiKey,
            Subdomain = subdomain,
            ProductFamilyHandle = family,
            BaseUrl = baseUrl
        });

        Assert.Equal(offendingKey is null, result.Succeeded);
        if (offendingKey is not null)
        {
            Assert.StartsWith(offendingKey, Assert.Single(result.Failures!));
        }
    }
}
