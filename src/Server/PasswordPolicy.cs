namespace FileExport.Server;

/// <summary>
/// Shared password input policy. Passwords have no minimum length or character-complexity
/// requirement; a newly assigned password must contain at least one character.
/// </summary>
internal static class PasswordPolicy
{
    internal const int MaximumLength = 256;

    internal static bool IsValid(string? password, bool allowEmpty = false) =>
        password is not null &&
        password.Length <= MaximumLength &&
        (allowEmpty || password.Length > 0);
}
