using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioOptionsTests
{
    [Fact]
    public void ResolveBaseAddress_UsesConfiguredBaseUrl()
    {
        var options = new MaxioOptions
        {
            ApiKey = "key",
            Subdomain = "ignored",
            ProductFamilyHandle = "family",
            BaseUrl = "https://billing.example.com/root"
        };

        Assert.Equal(new Uri("https://billing.example.com/root/"), options.ResolveBaseAddress());
    }

    [Fact]
    public void ResolveBaseAddress_DerivesUsHost_WhenNoOverrideIsSet()
    {
        var originalEnvironment = Environment.GetEnvironmentVariable("MAXIO_ENVIRONMENT");
        Environment.SetEnvironmentVariable("MAXIO_ENVIRONMENT", "US");
        try
        {
            var options = new MaxioOptions
            {
                ApiKey = "key",
                Subdomain = "example-site",
                ProductFamilyHandle = "family",
                BaseUrl = null
            };

            Assert.Equal(new Uri("https://example-site.chargify.com/"), options.ResolveBaseAddress());
        }
        finally
        {
            Environment.SetEnvironmentVariable("MAXIO_ENVIRONMENT", originalEnvironment);
        }
    }
}