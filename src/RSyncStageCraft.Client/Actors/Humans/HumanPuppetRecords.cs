namespace RSyncStageCraft.Core.Actors.Humans;

/// <summary>Human puppets must stay at global indices 200–439: both parent maps cover only those slots.</summary>
public static class HumanPuppetSlotRange
{
    public const int MinimumGlobalIndex = ActorSlotRange.MinimumGlobalIndex;
    public const int MaximumGlobalIndex = 439;
    public const int Count = MaximumGlobalIndex - MinimumGlobalIndex + 1;

    public static bool Contains(int globalIndex) => globalIndex is >= MinimumGlobalIndex and <= MaximumGlobalIndex;
}
