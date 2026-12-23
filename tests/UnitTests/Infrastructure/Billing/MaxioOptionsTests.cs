using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioOptionsTests
{
    private static MaxioOptions Valid() => new() { ApiKey = "key", Subdomain = "acme", ProductFamilyHandle = "plans" };

    [Fact]
    public void DerivesUsBaseAddressFromSubdomainByDefault()
    {
        var options = Valid();

        Assert.Empty(options.GetConfigurationProblems());
        Assert.Equal("https://acme.chargify.com", options.GetBaseAddress());
    }

    [Theory]
    [InlineData("US", "https://acme.chargify.com")]
    [InlineData("us", "https://acme.chargify.com")]
    [InlineData("EU", "https://acme.ebilling.maxio.com")]
    public void DerivesBaseAddressFromEnvironment(string environment, string expected)
    {
        var options = Valid();
        options.Environment = environment;

        Assert.Empty(options.GetConfigurationProblems());
        Assert.Equal(expected, options.GetBaseAddress());
    }

    [Theory]
    [InlineData("http://localhost:9999", "http://localhost:9999")]
    [InlineData("https://mock.example.test/", "https://mock.example.test")]
    [InlineData("https://connector.api.maxio.com/api/v1/billing", "https://connector.api.maxio.com/api/v1/billing")]
    public void UsesBaseUrlOverrideVerbatimInsteadOfSubdomain(string baseUrl, string expected)
    {
        var options = Valid();
        options.BaseUrl = baseUrl;
        options.Environment = "EU";

        Assert.Empty(options.GetConfigurationProblems());
        Assert.Equal(expected, options.GetBaseAddress());
    }

    [Fact]
    public void BaseUrlOverrideMakesSubdomainOptional()
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "plans", BaseUrl = "http://localhost:9999" };

        Assert.Empty(options.GetConfigurationProblems());
    }

    [Fact]
    public void ReportsEveryMissingSettingByNameOnly()
    {
        var problems = new MaxioOptions().GetConfigurationProblems();

        Assert.Equal(3, problems.Count);
        Assert.Contains(problems, p => p.StartsWith("Maxio:ApiKey"));
        Assert.Contains(problems, p => p.StartsWith("Maxio:ProductFamilyHandle"));
        Assert.Contains(problems, p => p.StartsWith("Maxio:Subdomain"));
    }

    [Theory]
    [InlineData("acme.evil.example/")]
    [InlineData("acme/path")]
    [InlineData("acme@host")]
    [InlineData("-acme")]
    public void RejectsSubdomainThatIsNotASingleHostLabel(string subdomain)
    {
        var options = Valid();
        options.Subdomain = subdomain;

        Assert.Single(options.GetConfigurationProblems());
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://example.test")]
    [InlineData("/relative")]
    public void RejectsInvalidBaseUrl(string baseUrl)
    {
        var options = Valid();
        options.BaseUrl = baseUrl;

        Assert.Single(options.GetConfigurationProblems());
    }

    [Fact]
    public void RejectsUnknownEnvironment()
    {
        var options = Valid();
        options.Environment = "MARS";

        Assert.Single(options.GetConfigurationProblems());
    }
}
