using System.Collections.Generic;

namespace PublicApiIntegrationTests;

/// <summary>
/// Non-secret placeholder Maxio settings so the PublicApi host starts in tests without real credentials
/// (the host refuses to start without them). The base URL points at a host that cannot resolve, so no
/// test can reach a real Maxio site by accident.
/// </summary>
public static class MaxioTestSettings
{
    public static readonly IReadOnlyDictionary<string, string?> Values = new Dictionary<string, string?>
    {
        ["Maxio:ApiKey"] = "test-api-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = "https://maxio.invalid",
    };
}
