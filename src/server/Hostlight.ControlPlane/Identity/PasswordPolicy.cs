namespace Hostlight.ControlPlane.Identity;

/// <summary>
/// Length-based password rules (NIST SP 800-63B): at least 12 characters, at most
/// 128, not the user name. No composition rules; any Unicode characters are allowed.
/// </summary>
public static class PasswordPolicy
{
    public const int MinLength = 12;
    public const int MaxLength = 128;

    /// <summary>Returns a message for the user, or null when the password is acceptable.</summary>
    public static string? Validate(string? password, string? userName)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength)
        {
            return $"Use at least {MinLength} characters for the password.";
        }
        if (password.Length > MaxLength)
        {
            return $"Use at most {MaxLength} characters for the password.";
        }
        if (string.IsNullOrWhiteSpace(password))
        {
            return "The password cannot be only spaces.";
        }
        if (userName is not null && string.Equals(password.Trim(), userName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return "The password cannot be the same as the user name.";
        }
        return null;
    }
}
