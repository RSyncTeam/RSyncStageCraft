using System.Security.Cryptography;

namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>
/// P2 synthetic names for Debug human puppets: the forename <c>Rsc</c> and a
/// surname of one uppercase letter and 14 lowercase letters, drawn from a
/// CSPRNG for every spawn attempt (about 70 bits). The 19-character name fits
/// the game's 64-byte name buffer with its NUL. Puppets that share a run get
/// different surname initials, so they stay distinguishable in Glamourer's
/// shortened log form (forename initial, surname initial, world; erratum E3).
/// The scheme is probabilistic: every guarantee comes from the host's checks,
/// never from the name.
/// </summary>
public static class HumanPuppetName
{
    public const string Forename = "Rsc";
    public const int SurnameLowercaseLetters = 14;

    /// <summary>"Rsc " plus a 15-letter surname.</summary>
    public const int Length = 19;

    /// <summary>The game's name buffer, including its terminator.</summary>
    public const int GameNameBufferBytes = ActorOwnershipTag.GameNameBufferBytes;

    /// <summary>
    /// A fresh name whose surname initial is not in <paramref name="initialsInUse"/>.
    /// Throws when all 26 initials are in use (never within the 20-actor total).
    /// </summary>
    public static string Create(IReadOnlySet<char> initialsInUse)
    {
        ArgumentNullException.ThrowIfNull(initialsInUse);
        var free = Enumerable.Range('A', 26).Select(value => (char)value).Where(letter => !initialsInUse.Contains(letter)).ToArray();
        if (free.Length == 0)
            throw new InvalidOperationException("every surname initial is in use");
        Span<char> surname = stackalloc char[1 + SurnameLowercaseLetters];
        surname[0] = free[RandomNumberGenerator.GetInt32(free.Length)];
        for (var i = 1; i < surname.Length; i++)
            surname[i] = (char)('a' + RandomNumberGenerator.GetInt32(26));
        return Forename + " " + new string(surname);
    }

    public static char SurnameInitial(string name) =>
        IsWellFormed(name) ? name[Forename.Length + 1] : throw new ArgumentException("not a P2 name", nameof(name));

    public static bool IsWellFormed(string? name) =>
        name is { Length: Length } &&
        name.StartsWith(Forename + " ", StringComparison.Ordinal) &&
        name[Forename.Length + 1] is >= 'A' and <= 'Z' &&
        name.AsSpan(Forename.Length + 2).IndexOfAnyExceptInRange('a', 'z') < 0;
}

/// <summary>
/// Generate a cryptographically random <c>uint</c> for each spawn.
/// Exclude 0 and 1337, which Glamourer reserves for its temporary lock.
/// Record the key in the in-memory spawn receipt. Generating the key
/// does not call Glamourer or change its state.
/// </summary>
public static class HumanPuppetKey
{
    public const uint Reserved = 1337;

    public static uint Create() => Create(static () => BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)));

    /// <summary>Test seam: draws from <paramref name="next"/> until a permitted key appears.</summary>
    internal static uint Create(Func<uint> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        while (true)
        {
            var key = next();
            if (IsPermitted(key))
                return key;
        }
    }

    public static bool IsPermitted(uint key) => key is not 0 and not Reserved;
}
