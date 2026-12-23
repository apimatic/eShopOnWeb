using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioOptionsTests
{
    [Fact]
    public void BindsFromTheMaxioConfigurationSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "key",
                ["Maxio:Subdomain"] = "acme",
                ["Maxio:ProductFamilyHandle"] = "family",
                ["Maxio:BaseUrl"] = "https://override.test"
            })
            .Build();

        var options = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>()!;

        Assert.Equal("key", options.ApiKey);
        Assert.Equal("acme", options.Subdomain);
        Assert.Equal("family", options.ProductFamilyHandle);
        Assert.Equal("https://override.test", options.BaseUrl);
        Assert.Empty(options.Validate());
    }

    [Fact]
    public void IsValidWithSubdomainAndNoBaseUrl()
    {
        var options = new MaxioOptions { ApiKey = "key", Subdomain = "acme", ProductFamilyHandle = "family", BaseUrl = "" };

        Assert.Empty(options.Validate());
        Assert.Equal("https://acme.chargify.com/", options.ResolveBaseAddress());
    }

    [Fact]
    public void IsValidWithBaseUrlAndNoSubdomain()
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family", BaseUrl = "http://localhost:9000" };

        Assert.Empty(options.Validate());
        Assert.Equal("http://localhost:9000/", options.ResolveBaseAddress());
    }

    [Fact]
    public void ReportsEveryMissingSettingByName()
    {
        var problems = new MaxioOptions().Validate();

        Assert.Contains(problems, p => p.Contains("Maxio:ApiKey"));
        Assert.Contains(problems, p => p.Contains("Maxio:ProductFamilyHandle"));
        Assert.Contains(problems, p => p.Contains("Maxio:Subdomain") && p.Contains("Maxio:BaseUrl"));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://billing.test")]
    [InlineData("/relative")]
    public void RejectsBaseUrlThatIsNotAbsoluteHttp(string baseUrl)
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family", BaseUrl = baseUrl };

        Assert.Contains(options.Validate(), p => p.Contains("Maxio:BaseUrl"));
    }

    [Theory]
    [InlineData("acme.evil.test/")]
    [InlineData("acme@evil")]
    [InlineData("-acme")]
    public void RejectsSubdomainThatIsNotASingleDnsLabel(string subdomain)
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family", Subdomain = subdomain };

        Assert.Contains(options.Validate(), p => p.Contains("Maxio:Subdomain"));
    }

    [Fact]
    public void RejectsUnknownEnvironment()
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family", Subdomain = "acme", Environment = "moon" };

        Assert.Contains(options.Validate(), p => p.Contains("Maxio:Environment"));
    }
}
