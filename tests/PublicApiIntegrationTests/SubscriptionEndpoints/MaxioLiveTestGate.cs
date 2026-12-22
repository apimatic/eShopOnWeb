using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Gate for integration tests that call the real Maxio Advanced Billing sandbox.
/// These tests run only when the sandbox credentials are available through the same
/// environment variables the application falls back to (MAXIO_API_KEY,
/// MAXIO_SITE_SUBDOMAIN, MAXIO_DEFAULT_PRODUCT_FAMILY). Without credentials the tests
/// are reported inconclusive instead of failing, so the suite stays runnable on any
/// machine.
/// </summary>
internal static class MaxioLiveTestGate
{
    public static bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAXIO_API_KEY")) &&
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN"));

    public static void Require()
    {
        if (!IsConfigured)
        {
            Assert.Inconclusive(
                "Maxio sandbox credentials are not available (set MAXIO_API_KEY and " +
                "MAXIO_SITE_SUBDOMAIN environment variables to run live billing tests).");
        }
    }

    public static string Subdomain => Environment.GetEnvironmentVariable("MAXIO_SITE_SUBDOMAIN")!;

    public static string ApiKey => Environment.GetEnvironmentVariable("MAXIO_API_KEY")!;
}