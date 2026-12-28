namespace MailClient.Core.Models;

// Stored as a number.
public enum SignInMethod
{
    Password = 0,

    // In the browser, at the provider. What is stored is a token instead of a password.
    Google = 1,
    Microsoft = 2,
}
