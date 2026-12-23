using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

public class MaxioOptionsTests
{
    private static MaxioOptions Usable() => new() { ApiKey = "key", Subdomain = "acme", ProductFamilyHandle = "family" };

    [Fact]
    public void BindsFromTheMaxioConfigurationSection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "key-from-config",
                ["Maxio:Subdomain"] = "site-from-config",
                ["Maxio:ProductFamilyHandle"] = "family-from-config",
                ["Maxio:BaseUrl"] = "https://override.example/api"
            })
            .Build();

        var options = configuration.GetSection(MaxioOptions.SectionName).Get<MaxioOptions>()!;

        Assert.Equal("key-from-config", options.ApiKey);
        Assert.Equal("site-from-config", options.Subdomain);
        Assert.Equal("family-from-config", options.ProductFamilyHandle);
        Assert.Equal("https://override.example/api", options.BaseUrl);
        Assert.Empty(options.GetConfigurationProblems());
    }

    [Fact]
    public void DerivesUsAddressFromSubdomainByDefault()
    {
        Assert.Equal("https://acme.chargify.com", Usable().ResolveBaseUrl());
    }

    [Fact]
    public void DerivesEuAddressFromSubdomain()
    {
        var options = Usable();
        options.Environment = "eu";

        Assert.Equal("https://acme.ebilling.maxio.com", options.ResolveBaseUrl());
    }

    [Theory]
    [InlineData("https://gateway.example/api/v1/billing", "https://gateway.example/api/v1/billing")]
    [InlineData("http://localhost:9999/", "http://localhost:9999")]
    [InlineData("  http://localhost:9999/maxio  ", "http://localhost:9999/maxio")]
    public void UsesBaseUrlInsteadOfSubdomainWhenSet(string baseUrl, string expected)
    {
        var options = Usable();
        options.BaseUrl = baseUrl;
        options.Environment = "EU";

        Assert.Equal(expected, options.ResolveBaseUrl());
        Assert.Empty(options.GetConfigurationProblems());
    }

    [Fact]
    public void BaseUrlMakesSubdomainOptional()
    {
        var options = new MaxioOptions { ApiKey = "key", ProductFamilyHandle = "family", BaseUrl = "http://localhost:9999" };

        Assert.Empty(options.GetConfigurationProblems());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void BlankBaseUrlFallsBackToSubdomain(string? baseUrl)
    {
        var options = Usable();
        options.BaseUrl = baseUrl;

        Assert.Equal("https://acme.chargify.com", options.ResolveBaseUrl());
    }

    [Fact]
    public void ReportsEveryMissingSettingByNameOnly()
    {
        var problems = new MaxioOptions().GetConfigurationProblems();

        Assert.Contains(problems, p => p.Contains("Maxio:ApiKey"));
        Assert.Contains(problems, p => p.Contains("Maxio:ProductFamilyHandle"));
        Assert.Contains(problems, p => p.Contains("Maxio:Subdomain"));
    }

    [Theory]
    [InlineData("evil.example/#")]
    [InlineData("a b")]
    [InlineData("acme.chargify.com")]
    public void RejectsSubdomainsThatAreNotPlainLabels(string subdomain)
    {
        var options = Usable();
        options.Subdomain = subdomain;

        Assert.Contains(options.GetConfigurationProblems(), p => p.Contains("Maxio:Subdomain"));
    }

    [Theory]
    [InlineData("ftp://example.com")]
    [InlineData("not a url")]
    [InlineData("/relative")]
    public void RejectsBaseUrlsThatAreNotAbsoluteHttp(string baseUrl)
    {
        var options = Usable();
        options.BaseUrl = baseUrl;

        Assert.Contains(options.GetConfigurationProblems(), p => p.Contains("Maxio:BaseUrl"));
    }

    [Fact]
    public void RejectsUnknownEnvironmentAndCollectionMethod()
    {
        var options = Usable();
        options.Environment = "MARS";
        options.PaymentCollectionMethod = "barter";

        var problems = options.GetConfigurationProblems();

        Assert.Contains(problems, p => p.Contains("Maxio:Environment"));
        Assert.Contains(problems, p => p.Contains("Maxio:PaymentCollectionMethod"));
    }
}
