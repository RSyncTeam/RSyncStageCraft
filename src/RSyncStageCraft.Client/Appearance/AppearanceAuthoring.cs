using System.Text;

namespace RSyncStageCraft.Core.Appearance;

public enum AppearanceReadStatus
{
    Ok,
    /// <summary>Penumbra or Glamourer is missing, too old, or its API is not available.</summary>
    Unavailable,
    /// <summary>The local player could not be found (for example during a zone change).</summary>
    PlayerNotFound,
    /// <summary>Another plugin has locked the player's Glamourer state; it cannot be read.</summary>
    StateLocked,
    /// <summary>Glamourer returned data that is not canonical Base64 within the size limit.</summary>
    InvalidData,
    Failed,
}

public sealed record AppearanceReadResult<T>(AppearanceReadStatus Status, T? Value = default)
{
    public bool Ok => Status == AppearanceReadStatus.Ok && Value is not null;
}

/// <summary>
/// Read-only access to the owner's own appearance. Implementations only
/// read: they never write to the player, change a collection, redraw, or apply
/// a design. Each Penumbra and Glamourer call is
/// made on the framework thread through the game-thread dispatcher.
/// </summary>
public interface IAppearanceCaptureReader
{
    /// <summary>The local player's Glamourer state and Penumbra resource list.</summary>
    Task<AppearanceReadResult<AppearanceCaptureRead>> ReadCurrentCharacterAsync(CancellationToken cancellationToken);
}

/// <summary>Capture is unavailable (no verified adapter is installed).</summary>
public sealed class UnavailableAppearanceCaptureReader : IAppearanceCaptureReader
{
    public static UnavailableAppearanceCaptureReader Instance { get; } = new();

    public Task<AppearanceReadResult<AppearanceCaptureRead>> ReadCurrentCharacterAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new AppearanceReadResult<AppearanceCaptureRead>(AppearanceReadStatus.Unavailable));
}

/// <summary>
/// The owner's appearance entries on the server: the transfer client the
/// Appearances tab lists, renames, publishes and deletes through, and the
/// entry-name rule. The older capture-and-upload workflow of format-1 bundles
/// is retired. Human looks are saved and uploaded by
/// <see cref="RSyncStageCraft.Core.Actors.Humans.HumanLookCatalogue"/>.
/// </summary>
public sealed class AppearanceAuthoring
{
    /// <summary>The longest entry name the server accepts, in UTF-8 bytes.</summary>
    public const int MaximumNameBytes = 64;

    private readonly AppearanceTransferClient client;

    public AppearanceAuthoring(AppearanceTransferClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        this.client = client;
    }

    public AppearanceTransferClient Client => client;

    public static bool IsValidName(string? name) =>
        name is not null && name.Trim().Length > 0 && Encoding.UTF8.GetByteCount(name.Trim()) <= MaximumNameBytes &&
        !name.Any(char.IsControl);
}
