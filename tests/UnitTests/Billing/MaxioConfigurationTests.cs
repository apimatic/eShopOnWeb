using System.Net;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Billing;

public class MaxioConfigurationTests
{
    [Theory]
    [InlineData("US", "my-site", "https://my-site.chargify.com")]
    [InlineData("us", "my-site", "https://my-site.chargify.com")]
    [InlineData("EU", "my-site", "https://my-site.ebilling.maxio.com")]
    public void BaseUrl_ComesFromSpecServerTemplates(string environment, string subdomain, string expected)
    {
        var options = new MaxioOptions { Environment = environment, Subdomain = subdomain };

        Assert.Equal(expected, options.ResolveBaseUrl());
    }

    [Fact]
    public void BaseUrl_OverrideIsUsedVerbatim()
    {
        var options = new MaxioOptions
        {
            Environment = "US",
            Subdomain = "ignored",
            BaseUrl = "https://maxio-proxy.example.test/api"
        };

        Assert.Equal("https://maxio-proxy.example.test/api", options.ResolveBaseUrl());
    }

    [Fact]
    public void MissingSubdomain_FailsClearly()
    {
        var options = new MaxioOptions { Environment = "US" };

        var exception = Assert.Throws<InvalidOperationException>(() => options.ResolveBaseUrl());
        Assert.Contains("Maxio:Subdomain", exception.Message);
    }

    [Fact]
    public void References_AreStableAndDistinctPerPlan()
    {
        var customer = MaxioReferenceBuilder.Customer("user-42");
        var pro = MaxioReferenceBuilder.Subscription("user-42", "eshop-pro");
        var basic = MaxioReferenceBuilder.Subscription("user-42", "basic-plan");

        Assert.Equal(customer, MaxioReferenceBuilder.Customer("user-42"));
        Assert.Equal(pro, MaxioReferenceBuilder.Subscription("user-42", "eshop-pro"));
        Assert.NotEqual(pro, basic);
        Assert.StartsWith(customer + ":", pro);
    }

    [Fact]
    public void ApiException_ParsesSpecErrorShapes_WithoutLeakingCredentials()
    {
        var exception = new MaxioApiException(HttpStatusCode.UnprocessableEntity,
            new[] { "Reference: has already been taken" });

        Assert.Contains("422", exception.Message);
        Assert.Contains("Reference", exception.Message);
        Assert.DoesNotContain("Authorization", exception.Message);
    }
}
