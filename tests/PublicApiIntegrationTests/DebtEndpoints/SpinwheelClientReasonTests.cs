using System.Net;
using Microsoft.eShopWeb.PublicApi.Spinwheel;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.DebtEndpoints;

[TestClass]
public class SpinwheelClientReasonTests
{
    [TestMethod]
    public void StatusEnvelope_UsesDescAndMessage()
    {
        var body = @"{""status"":{""code"":404,""desc"":""USER_NOT_CONNECTED"",""messages"":[{""desc"":""No connection was found.""}]}}";

        var reason = SpinwheelClient.ExtractReason(body, HttpStatusCode.NotFound, "fallback");

        StringAssert.Contains(reason, "USER_NOT_CONNECTED");
        StringAssert.Contains(reason, "No connection was found.");
    }

    [TestMethod]
    public void FlatError_UsesErrorString()
    {
        var body = @"{""status"":403,""error"":""Secure endpoint access denied. Please contact your Spinwheel representative""}";

        var reason = SpinwheelClient.ExtractReason(body, HttpStatusCode.Forbidden, "fallback");

        StringAssert.Contains(reason, "Secure endpoint access denied");
    }

    [TestMethod]
    public void ErrorCodeObject_UsesCode()
    {
        var body = @"{""error"":{""code"":""INTERNAL_SERVER_ERROR""}}";

        var reason = SpinwheelClient.ExtractReason(body, HttpStatusCode.InternalServerError, "fallback");

        Assert.AreEqual("INTERNAL_SERVER_ERROR", reason);
    }

    [TestMethod]
    public void NonJson_UsesFallback()
    {
        var reason = SpinwheelClient.ExtractReason("not json", HttpStatusCode.BadGateway, "fallback");
        Assert.AreEqual("fallback", reason);
    }
}
