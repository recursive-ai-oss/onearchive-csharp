
namespace RecursiveAI.OneArchive;

/// <summary>
/// A password for an encrypted archive. A <see cref="string"/>, a <c>char[]</c> or a <see cref="ReadOnlyMemory{T}"/> of
/// <see langword="char"/> converts to it implicitly, so <c>Password = "secret"</c> works; an array can be cleared by
/// the caller once the archive is done. The text is never copied into messages, logs or <see cref="ToString"/>.
/// Writers tell no password (a null <see cref="string"/> or array, the default value) from an empty one (an empty
/// string, array or block of characters): the first writes without encryption, the second is refused. Readers treat both
/// as no password.
/// Zip encodes it as UTF-8 and 7z as UTF-16, as the formats' other tools do.
/// </summary>
public readonly struct ArchivePassword
{
    private readonly ReadOnlyMemory<char> _chars;

    /// <summary>Creates a password from characters.</summary>
    /// <param name="chars">The password text. The default block means no password; an empty slice of anything else is an empty password.</param>
    public ArchivePassword(ReadOnlyMemory<char> chars) => _chars = chars;

    /// <summary>Gets a value indicating whether there is no password.</summary>
    public bool IsEmpty => _chars.IsEmpty;

    // An empty slice still refers to its string or array; no password refers to nothing.
    internal bool IsGivenEmpty => _chars.IsEmpty && !_chars.Equals(default(ReadOnlyMemory<char>));

    // A writer asked to encrypt under an empty password must not write a plain archive instead.
    internal void ThrowIfGivenEmpty()
    {
        if (IsGivenEmpty)
        {
            throw new ArgumentException("The password is empty. Pass null to write without encryption.");
        }
    }

    /// <summary>Gets the password characters.</summary>
    public ReadOnlyMemory<char> Memory => _chars;

    /// <summary>Converts a string; <see langword="null"/> means no password.</summary>
    /// <param name="password">The password.</param>
    public static implicit operator ArchivePassword(string? password) => new(password.AsMemory());

    /// <summary>Converts a character array.</summary>
    /// <param name="password">The password, which the caller may clear afterwards.</param>
    public static implicit operator ArchivePassword(char[]? password) => new(password.AsMemory());

    /// <summary>Converts a block of characters.</summary>
    /// <param name="password">The password.</param>
    public static implicit operator ArchivePassword(ReadOnlyMemory<char> password) => new(password);

    /// <summary>Converts to the characters.</summary>
    /// <param name="password">The password.</param>
    public static implicit operator ReadOnlyMemory<char>(ArchivePassword password) => password._chars;

    /// <summary>Returns a fixed text; the password itself is never shown.</summary>
    /// <returns>A placeholder.</returns>
    public override string ToString() => IsEmpty ? "(no password)" : "(password)";
}
