using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioSettingsTests
{
    [Fact]
    public void DerivesBaseAddressFromSubdomainUsingTheSpecServerTemplate()
    {
        var options = new MaxioOptions { ApiKey = "key", Subdomain = "acme-billing", ProductFamilyHandle = "family" };

        Assert.True(MaxioSettings.TryCreate(options, out var settings, out var problems));
        Assert.Empty(problems);
        Assert.Equal("https://acme-billing.chargify.com/", settings!.BaseAddress.AbsoluteUri);
        Assert.Equal("key", settings.ApiKey);
        Assert.Equal("family", settings.ProductFamilyHandle);
    }

    [Theory]
    [InlineData("https://eu-site.ebilling.maxio.com", "https://eu-site.ebilling.maxio.com/")]
    [InlineData("https://eu-site.ebilling.maxio.com/", "https://eu-site.ebilling.maxio.com/")]
    [InlineData("http://localhost:8080/maxio", "http://localhost:8080/maxio/")]
    public void BaseUrlOverrideWinsOverSubdomain(string baseUrl, string expected)
    {
        var options = new MaxioOptions { ApiKey = "key", Subdomain = "ignored", BaseUrl = baseUrl, ProductFamilyHandle = "family" };

        Assert.True(MaxioSettings.TryCreate(options, out var settings, out _));
        Assert.Equal(expected, settings!.BaseAddress.AbsoluteUri);
        Assert.Equal(expected + "site.json", new Uri(settings.BaseAddress, "site.json").AbsoluteUri);
    }

    [Fact]
    public void BaseUrlAloneIsEnoughToAddressTheApi()
    {
        var options = new MaxioOptions { ApiKey = "key", BaseUrl = "https://example.test", ProductFamilyHandle = "family" };

        Assert.True(MaxioSettings.TryCreate(options, out _, out _));
    }

    [Fact]
    public void ReportsEveryMissingSettingByNameOnly()
    {
        Assert.False(MaxioSettings.TryCreate(new MaxioOptions(), out var settings, out var problems));

        Assert.Null(settings);
        Assert.Contains(problems, problem => problem.Contains("Maxio:ApiKey"));
        Assert.Contains(problems, problem => problem.Contains("Maxio:ProductFamilyHandle"));
        Assert.Contains(problems, problem => problem.Contains("Maxio:Subdomain") && problem.Contains("Maxio:BaseUrl"));
    }

    [Theory]
    [InlineData("evil.example.com/path")]
    [InlineData("acme.chargify.com")]
    [InlineData("acme@attacker")]
    [InlineData("-acme")]
    [InlineData("ac me")]
    public void RejectsASubdomainThatIsNotASingleDnsLabel(string subdomain)
    {
        var options = new MaxioOptions { ApiKey = "key", Subdomain = subdomain, ProductFamilyHandle = "family" };

        Assert.False(MaxioSettings.TryCreate(options, out _, out var problems));
        Assert.Contains(problems, problem => problem.Contains("Maxio:Subdomain"));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("/relative")]
    [InlineData("ftp://example.test")]
    [InlineData("https://example.test/?x=1")]
    public void RejectsAnUnusableBaseUrl(string baseUrl)
    {
        var options = new MaxioOptions { ApiKey = "key", BaseUrl = baseUrl, ProductFamilyHandle = "family" };

        Assert.False(MaxioSettings.TryCreate(options, out _, out var problems));
        Assert.Contains(problems, problem => problem.Contains("Maxio:BaseUrl"));
    }

    [Fact]
    public void ProblemsNeverEchoConfiguredValues()
    {
        var options = new MaxioOptions { ApiKey = "super-secret-key", Subdomain = "bad subdomain", ProductFamilyHandle = "" };

        Assert.False(MaxioSettings.TryCreate(options, out _, out var problems));
        Assert.DoesNotContain(problems, problem => problem.Contains("super-secret-key") || problem.Contains("bad subdomain"));
    }
}
