using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSettingsTest
{
    private static List<ValidationResult> Validate(MaxioSettings settings)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(settings, new ValidationContext(settings), results, validateAllProperties: true);
        return results;
    }

    [TestMethod]
    public void BlankSettingsNameEveryMissingKeyButNoValue()
    {
        var messages = Validate(new MaxioSettings()).Select(r => r.ErrorMessage).ToList();

        CollectionAssert.Contains(messages, "Maxio:ApiKey is not configured.");
        CollectionAssert.Contains(messages, "Maxio:ProductFamilyHandle is not configured.");
        CollectionAssert.Contains(messages, "Maxio:Subdomain (or Maxio:BaseUrl) is not configured.");
    }

    [TestMethod]
    public void BaseUrlStandsInForTheSubdomain()
    {
        var results = Validate(new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://billing.example.test" });
        Assert.AreEqual(0, results.Count);
    }

    [TestMethod]
    public void HostRefusesToStartWithInvalidMaxioSettings()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:BaseUrl"] = "not a url" })));

        var ex = Assert.ThrowsException<OptionsValidationException>(() => factory.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:BaseUrl");
    }
}
