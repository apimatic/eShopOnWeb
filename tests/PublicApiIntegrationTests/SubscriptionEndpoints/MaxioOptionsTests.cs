using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioOptionsTests
{
    [TestMethod]
    public void BaseAddress_IsDerivedFromSpecServerTemplate_WhenNoOverrideIsSet()
    {
        var options = new MaxioOptions
        {
            ApiKey = "not-a-real-key",
            Subdomain = "sandbox-site",
            ProductFamilyHandle = "some-family"
        };

        Assert.AreEqual("https://sandbox-site.chargify.com/", options.GetBaseAddress());
    }

    [TestMethod]
    public void BaseAddress_IsUsedVerbatim_WhenOverrideIsSet()
    {
        const string overrideUrl = "https://custom.maxio.example/api/";
        var options = new MaxioOptions
        {
            ApiKey = "not-a-real-key",
            Subdomain = "sandbox-site",
            ProductFamilyHandle = "some-family",
            BaseUrl = overrideUrl
        };

        Assert.AreEqual(overrideUrl, options.GetBaseAddress());
    }

    [TestMethod]
    public void Validation_AllowsMissingSubdomainWhenBaseUrlOverrideIsSet()
    {
        var options = new MaxioOptions
        {
            ApiKey = "not-a-real-key",
            ProductFamilyHandle = "some-family",
            BaseUrl = "https://custom.maxio.example/api/"
        };

        var results = new List<ValidationResult>();
        Assert.IsTrue(Validator.TryValidateObject(options, new ValidationContext(options), results,
            validateAllProperties: true));
        Assert.AreEqual(0, results.Count);
    }

    [TestMethod]
    public void Validation_RequiresSubdomainWhenBaseUrlOverrideIsAbsent()
    {
        var options = new MaxioOptions
        {
            ApiKey = "not-a-real-key",
            ProductFamilyHandle = "some-family"
        };

        var results = new List<ValidationResult>();
        Assert.IsFalse(Validator.TryValidateObject(options, new ValidationContext(options), results,
            validateAllProperties: true));
        Assert.IsTrue(results.Exists(r => r.MemberNames.Contains(nameof(MaxioOptions.Subdomain))));
    }

    [TestMethod]
    public void BaseAddress_RejectsRelativeOverride()
    {
        var options = new MaxioOptions
        {
            ApiKey = "not-a-real-key",
            Subdomain = "sandbox-site",
            ProductFamilyHandle = "some-family",
            BaseUrl = "/relative/path"
        };

        Assert.ThrowsException<OptionsValidationException>(() => options.GetBaseAddress());
    }
}
