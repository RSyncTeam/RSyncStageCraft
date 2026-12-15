using System.Security.Cryptography;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using GameObjectStruct = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using RenderSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace RSyncStageCraft.Adapters;

/// <summary>
/// Read-only native readers of a human object's draw object and skeleton,
/// shared by capture, the shared actor and the skeleton diagnostic. They read
/// memory only: no write, no IPC, no game function call.
/// </summary>
internal static unsafe class HumanSkeletonNative
{
    private static bool IsHumanDrawObject(GameObjectStruct* gameObject)
    {
        var draw = gameObject->DrawObject;
        if (draw == null || ((SceneObject*)draw)->GetObjectType() != FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType.CharacterBase)
            return false;
        return ((CharacterBase*)draw)->GetModelType() == CharacterBase.ModelType.Human;
    }

    /// <summary>
    /// Read only: the address of the object's human draw
    /// object, or 0 when it has none. Compared only, never dereferenced by the
    /// caller.
    /// </summary>
    internal static nint HumanDrawObject(nint address)
    {
        try
        {
            var gameObject = (GameObjectStruct*)address;
            return gameObject != null && IsHumanDrawObject(gameObject) ? (nint)gameObject->DrawObject : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// R-6, read only: for each partial skeleton of the object's human draw
    /// object, the hashed resource file name, the bone count, and hashes of the
    /// bone names, parent indices and reference pose. No path or binary data.
    /// </summary>
    internal static IReadOnlyList<KeyValuePair<string, string>> SkeletonSummary(nint address, string prefix)
    {
        var facts = new List<KeyValuePair<string, string>>();
        try
        {
            var gameObject = (GameObjectStruct*)address;
            if (gameObject == null || !IsHumanDrawObject(gameObject))
            {
                facts.Add(new(prefix + " skeleton", "no human draw object"));
                return facts;
            }
            var skeleton = (RenderSkeleton*)((CharacterBase*)gameObject->DrawObject)->Skeleton;
            if (skeleton == null)
            {
                facts.Add(new(prefix + " skeleton", "none"));
                return facts;
            }
            facts.Add(new(prefix + " skeleton partials", skeleton->PartialSkeletonCount.ToString()));
            for (var i = 0; i < skeleton->PartialSkeletonCount; i++)
            {
                var handle = skeleton->PartialSkeletons[i].SkeletonResourceHandle;
                var key = $"{prefix} skeleton {i}";
                if (handle == null)
                {
                    facts.Add(new(key, "no resource"));
                    continue;
                }
                var havok = handle->HavokSkeleton;
                var names = new StringBuilder();
                var parents = Array.Empty<byte>();
                var pose = Array.Empty<byte>();
                if (havok != null)
                {
                    for (var bone = 0; bone < havok->Bones.Length; bone++)
                        names.Append(havok->Bones.Data[bone].Name.String).Append('\n');
                    parents = new ReadOnlySpan<byte>(havok->ParentIndices.Data, havok->ParentIndices.Length * sizeof(short)).ToArray();
                    pose = new ReadOnlySpan<byte>(havok->ReferencePose.Data, havok->ReferencePose.Length * sizeof(hkQsTransformf)).ToArray();
                }
                facts.Add(new(key, $"file {Hash(Encoding.UTF8.GetBytes(handle->FileName.ToString()))}, bones {handle->BoneCount}, " +
                    $"names {Hash(Encoding.UTF8.GetBytes(names.ToString()))}, parents {Hash(parents)}, reference pose {Hash(pose)}"));
            }
        }
        catch (Exception exception)
        {
            facts.Add(new(prefix + " skeleton", $"unreadable ({exception.GetType().Name})"));
        }
        return facts;
    }

    /// <summary>
    /// SK-1, read only, memory only: each partial skeleton's resource file
    /// name, in slot order (null for a slot with no resource), from the same
    /// handles <see cref="SkeletonSummary"/> reads; null when there is no
    /// human draw object or skeleton. For the diagnostic's classification
    /// only: the names are never logged.
    /// </summary>
    internal static IReadOnlyList<string?>? SkeletonFiles(nint address)
    {
        var gameObject = (GameObjectStruct*)address;
        if (gameObject == null || !IsHumanDrawObject(gameObject))
            return null;
        var skeleton = (RenderSkeleton*)((CharacterBase*)gameObject->DrawObject)->Skeleton;
        if (skeleton == null)
            return null;
        var files = new List<string?>(skeleton->PartialSkeletonCount);
        for (var i = 0; i < skeleton->PartialSkeletonCount; i++)
        {
            var handle = skeleton->PartialSkeletons[i].SkeletonResourceHandle;
            files.Add(handle == null ? null : handle->FileName.ToString());
        }
        return files;
    }

    /// <summary>
    /// Read only, memory only: for each partial skeleton of the
    /// object's human draw object, in slot order, its bone names (null for a
    /// slot with no skeleton resource; empty when the resource has no Havok
    /// skeleton). Null when there is no human draw object or skeleton, or the
    /// read fails. The capture uses the names only to classify the profile's
    /// bones and never stores, logs or hashes them here.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<string>?>? SkeletonBoneNames(nint address)
    {
        try
        {
            var gameObject = (GameObjectStruct*)address;
            if (gameObject == null || !IsHumanDrawObject(gameObject))
                return null;
            var skeleton = (RenderSkeleton*)((CharacterBase*)gameObject->DrawObject)->Skeleton;
            if (skeleton == null)
                return null;
            var partials = new List<IReadOnlyList<string>?>(skeleton->PartialSkeletonCount);
            for (var i = 0; i < skeleton->PartialSkeletonCount; i++)
            {
                var handle = skeleton->PartialSkeletons[i].SkeletonResourceHandle;
                if (handle == null)
                {
                    partials.Add(null);
                    continue;
                }
                var havok = handle->HavokSkeleton;
                var names = new List<string>(havok != null ? havok->Bones.Length : 0);
                if (havok != null)
                {
                    for (var bone = 0; bone < havok->Bones.Length; bone++)
                        names.Add(havok->Bones.Data[bone].Name.String ?? string.Empty);
                }
                partials.Add(names);
            }
            return partials;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>A short SHA-256 prefix: enough to compare, nothing to reconstruct.</summary>
    internal static string Hash(ReadOnlySpan<byte> data) => Convert.ToHexString(SHA256.HashData(data))[..16].ToLowerInvariant();
}
