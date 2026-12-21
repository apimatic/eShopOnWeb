using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseAddress_DerivesFromSubdomainUsingSpecServerTemplate()
    {
        var options = new MaxioOptions { ApiKey = "key", Subdomain = "acme", ProductFamilyHandle = "family" };

        var baseAddress = options.ResolveBaseAddress();

        Assert.Equal(new Uri("https://acme.chargify.com"), baseAddress);
    }

    [Fact]
    public void ResolveBaseAddress_UsesBaseUrlVerbatimWhenSet()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "ignored",
            ProductFamilyHandle = "family",
            BaseUrl = "https://billing.example.com/ab-api/"
        };

        var baseAddress = options.ResolveBaseAddress();

        Assert.Equal(new Uri("https://billing.example.com/ab-api/"), baseAddress);
    }

    [Fact]
    public void ResolveBaseAddress_ThrowsWhenBaseUrlIsNotAnAbsoluteHttpAddress()
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family", BaseUrl = "not-a-url" };

        Assert.Throws<InvalidOperationException>(() => options.ResolveBaseAddress());
    }

    [Fact]
    public void ResolveBaseAddress_ThrowsWhenNeitherBaseUrlNorSubdomainIsSet()
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family" };

        Assert.Throws<InvalidOperationException>(() => options.ResolveBaseAddress());
    }

    [Fact]
    public void Validator_FailsWhenRequiredValuesAreMissing()
    {
        var validator = new MaxioOptionsValidator();

        var result = validator.Validate(null, new MaxioOptions());

        Assert.True(result.Failed);
        Assert.Contains(result.Failures, f => f.Contains("Maxio:ApiKey"));
        Assert.Contains(result.Failures, f => f.Contains("Maxio:ProductFamilyHandle"));
        Assert.Contains(result.Failures, f => f.Contains("Maxio:BaseUrl"));
        Assert.Contains(result.Failures, f => f.Contains("Maxio:Subdomain"));
    }

    [Fact]
    public void Validator_PassesWhenFullyConfiguredWithSubdomain()
    {
        var validator = new MaxioOptionsValidator();

        var result = validator.Validate(null, new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "acme",
            ProductFamilyHandle = "family"
        });

        Assert.True(result.Succeeded);
    }

    [Fact]
    public void Validator_PassesWhenFullyConfiguredWithBaseUrlOverride()
    {
        var validator = new MaxioOptionsValidator();

        var result = validator.Validate(null, new MaxioOptions
        {
            ApiKey = "key",
            ProductFamilyHandle = "family",
            BaseUrl = "https://billing.example.com"
        });

        Assert.True(result.Succeeded);
    }
}