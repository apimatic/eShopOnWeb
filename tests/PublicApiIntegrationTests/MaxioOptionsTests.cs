using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class MaxioOptionsTests
{
    private static MaxioOptions Valid() => new() { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f" };

    [TestMethod]
    public void ValidOptionsPass() => Assert.IsNull(MaxioOptions.Validate(Valid()));

    [TestMethod]
    public void BlankApiKeyFailsAndNamesTheKey()
    {
        var o = Valid(); o.ApiKey = " ";
        StringAssert.Contains(MaxioOptions.Validate(o), "Maxio:ApiKey");
    }

    [TestMethod]
    public void RelativeBaseUrlFails()
    {
        var o = Valid(); o.BaseUrl = "not-a-url";
        StringAssert.Contains(MaxioOptions.Validate(o), "Maxio:BaseUrl");
    }
}
