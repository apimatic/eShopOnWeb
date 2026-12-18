namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public class SubscriberProfile
{
    public SubscriberProfile(string userId, string userName, string email, string firstName, string lastName)
    {
        UserId = userId;
        UserName = userName;
        Email = email;
        FirstName = firstName;
        LastName = lastName;
    }

    public string UserId { get; }
    public string UserName { get; }
    public string Email { get; }
    public string FirstName { get; }
    public string LastName { get; }
}
