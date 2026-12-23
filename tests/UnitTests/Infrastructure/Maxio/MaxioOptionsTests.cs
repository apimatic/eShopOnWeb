using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioOptionsTests
{
    private static MaxioOptions Valid() => new()
    {
        ApiKey = "unit-test-api-key",
        Subdomain = "acme",
        ProductFamilyHandle = "family-a"
    };

    [Fact]
    public void DerivesUsHostFromSubdomainByDefault()
    {
        var options = Valid();

        Assert.Empty(options.GetConfigurationProblems());
        Assert.Equal("https://acme.chargify.com/", options.GetBaseAddress().AbsoluteUri);
    }

    [Theory]
    [InlineData("US", "https://acme.chargify.com/")]
    [InlineData("us", "https://acme.chargify.com/")]
    [InlineData("EU", "https://acme.ebilling.maxio.com/")]
    public void DerivesHostFromEnvironment(string environment, string expected)
    {
        var options = Valid();
        options.Environment = environment;

        Assert.Empty(options.GetConfigurationProblems());
        Assert.Equal(expected, options.GetBaseAddress().AbsoluteUri);
    }

    [Theory]
    [InlineData("https://billing.example.test", "https://billing.example.test/")]
    [InlineData("https://billing.example.test/", "https://billing.example.test/")]
    [InlineData("http://localhost:9099/maxio-stub", "http://localhost:9099/maxio-stub/")]
    public void BaseUrlOverridesSubdomainAndEnvironment(string baseUrl, string expected)
    {
        var options = Valid();
        options.Environment = "not-a-region";
        options.Subdomain = null;
        options.BaseUrl = baseUrl;

        Assert.Empty(options.GetConfigurationProblems());
        Assert.Equal(expected, options.GetBaseAddress().AbsoluteUri);
    }

    [Theory]
    [InlineData("billing.example.test")]
    [InlineData("ftp://billing.example.test")]
    [InlineData("https://billing.example.test/?key=value")]
    public void RejectsBaseUrlThatIsNotAPlainHttpAddress(string baseUrl)
    {
        var options = Valid();
        options.BaseUrl = baseUrl;

        Assert.Contains(options.GetConfigurationProblems(), p => p.StartsWith("Maxio:BaseUrl"));
    }

    [Theory]
    [InlineData("acme.evil.example/")]
    [InlineData("acme/path")]
    [InlineData("acme@host")]
    [InlineData("-acme")]
    public void RejectsSubdomainThatIsNotAHostLabel(string subdomain)
    {
        var options = Valid();
        options.Subdomain = subdomain;

        Assert.Contains(options.GetConfigurationProblems(), p => p.StartsWith("Maxio:Subdomain"));
        Assert.Throws<InvalidOperationException>(() => options.GetBaseAddress());
    }

    [Fact]
    public void RejectsUnknownEnvironment()
    {
        var options = Valid();
        options.Environment = "MARS";

        Assert.Contains(options.GetConfigurationProblems(), p => p.StartsWith("Maxio:Environment"));
    }

    [Fact]
    public void ReportsEveryMissingSettingByKeyName()
    {
        var problems = new MaxioOptions().GetConfigurationProblems();

        Assert.Contains(problems, p => p.StartsWith("Maxio:ApiKey"));
        Assert.Contains(problems, p => p.StartsWith("Maxio:ProductFamilyHandle"));
        Assert.Contains(problems, p => p.StartsWith("Maxio:Subdomain"));
    }

    [Fact]
    public void ProblemsNeverContainSettingValues()
    {
        var options = new MaxioOptions { ApiKey = "super-secret-value", Subdomain = "bad subdomain!", Environment = "MARS" };

        Assert.DoesNotContain(options.GetConfigurationProblems(), p => p.Contains("super-secret-value") || p.Contains("bad subdomain!") || p.Contains("MARS"));
    }
}
