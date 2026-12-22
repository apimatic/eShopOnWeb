using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Per-test host/user/token plumbing: every test method gets its own Identity user (claim
/// rows are keyed by username), so tests never observe each other's subscription claims —
/// whether or not the in-memory store is shared across hosts in the process.
/// </summary>
public abstract class SubscriptionTestBase
{
    public TestContext TestContext { get; set; } = null!;

    protected MaxioStubHandler Stub { get; private set; } = null!;
    protected MaxioTestHost Host { get; private set; } = null!;
    protected string Username { get; private set; } = null!;
    protected string Token { get; private set; } = null!;

    [TestInitialize]
    public async Task InitializeAsync()
    {
        Stub = new MaxioStubHandler();
        Host = new MaxioTestHost(Stub);

        // A unique username per test method keeps per-user claim rows independent.
        var testName = TestContext?.TestName ?? "test";
        Username = "t-" + string.Concat(testName.ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) ? c : '-'))
            + "-" + Guid.NewGuid().ToString("N")[..6];
        await Host.EnsureTestUserAsync(Username);
        Token = await Host.AuthenticateAsync(Username);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Host?.Dispose();
    }
}