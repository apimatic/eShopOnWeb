using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi;

public class MaxioSettingsTests
{
    private static MaxioSettings Resolve(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptions(config);
        return services.BuildServiceProvider().GetRequiredService<IOptions<MaxioSettings>>().Value;
    }

    [Fact]
    public void BindsFromMaxioSection()
    {
        var s = Resolve(new() { ["Maxio:ApiKey"] = "k", ["Maxio:Subdomain"] = "site", ["Maxio:ProductFamilyHandle"] = "fam" });
        Assert.Equal("site", s.Subdomain);
        Assert.Equal("fam", s.ProductFamilyHandle);
        Assert.Null(s.BaseUrl);
    }

    [Fact]
    public void BaseUrlAloneSatisfiesSubdomain()
    {
        var s = Resolve(new() { ["Maxio:ApiKey"] = "k", ["Maxio:BaseUrl"] = "http://localhost:1234", ["Maxio:ProductFamilyHandle"] = "fam" });
        Assert.Equal("http://localhost:1234", s.BaseUrl);
    }

    [Theory]
    [InlineData("Maxio:ApiKey")]
    [InlineData("Maxio:ProductFamilyHandle")]
    [InlineData("Maxio:Subdomain")]
    public void MissingRequiredValueFailsValidation(string missing)
    {
        var values = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "k", ["Maxio:Subdomain"] = "site", ["Maxio:ProductFamilyHandle"] = "fam",
        };
        values.Remove(missing);
        Assert.Throws<OptionsValidationException>(() => Resolve(values));
    }
}
