namespace MaxioAdvancedBilling.Servers;

public enum ServerEnvironment
{
    /// <summary>
    /// Default Advanced Billing environment hosted in US. Valid for the majority of our customers.
    /// </summary>
    Us,
    /// <summary>
    /// Advanced Billing environment hosted in EU. Use only when you requested EU hosting for your AB account.
    /// </summary>
    Eu,
}

public static class ServerEnvironmentExtensions
{
    extension(ServerEnvironment)
    {
        public static ServerEnvironment Default() => ServerEnvironment.Us;
    }
}
