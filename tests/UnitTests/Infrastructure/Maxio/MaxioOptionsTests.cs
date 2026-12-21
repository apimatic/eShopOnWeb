using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseUrl_DerivesFromSubdomain()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "cp-exp-4",
            ProductFamilyHandle = "eshop-subscribe"
        };

        var baseUrl = options.ResolveBaseUrl();

        Assert.Equal("https://cp-exp-4.chargify.com/", baseUrl.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_UsesOverrideVerbatim()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "ignored",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = "https://billing.example.test/api/"
        };

        var baseUrl = options.ResolveBaseUrl();

        // Non-empty paths are not given a trailing slash by Uri.ToString().
        Assert.Equal("https://billing.example.test/api", baseUrl.ToString());
    }

    [Fact]
    public void ResolveBaseUrl_MissingPieces_ThrowsNamingOnlyKeyNames()
    {
        var options = new MaxioOptions();

        var exception = Assert.Throws<BillingNotConfiguredException>(() => options.ResolveBaseUrl());

        Assert.Contains("Maxio:ApiKey", exception.Message);
        Assert.Contains("Maxio:ProductFamilyHandle", exception.Message);
        Assert.Contains("Maxio:Subdomain", exception.Message);
    }

    [Fact]
    public void Validate_SubdomainNotRequiredWhenBaseUrlGiven()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            ProductFamilyHandle = "eshop-subscribe",
            BaseUrl = "https://billing.example.test"
        };

        options.Validate(); // must not throw
    }
}