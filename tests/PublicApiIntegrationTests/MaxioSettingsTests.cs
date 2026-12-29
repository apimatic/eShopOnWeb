using System.Collections.Generic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioSettingsTests
{
    private static IOptions<MaxioSettings> Resolve(Dictionary<string, string?> values)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptions(config);
        return services.BuildServiceProvider().GetRequiredService<IOptions<MaxioSettings>>();
    }

    [TestMethod]
    public void MissingApiKey_FailsValidation()
    {
        var options = Resolve(new() { ["Maxio:Subdomain"] = "s", ["Maxio:ProductFamilyHandle"] = "f" });
        Assert.ThrowsException<OptionsValidationException>(() => _ = options.Value);
    }

    [TestMethod]
    public void BaseUrlWithoutSubdomain_IsAccepted()
    {
        var options = Resolve(new() { ["Maxio:ApiKey"] = "k", ["Maxio:BaseUrl"] = "http://localhost:1", ["Maxio:ProductFamilyHandle"] = "f" });
        Assert.AreEqual("http://localhost:1", options.Value.BaseUrl);
    }
}
