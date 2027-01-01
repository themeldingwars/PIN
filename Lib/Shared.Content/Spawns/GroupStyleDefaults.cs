namespace Shared.Content.Spawns;

/// <summary>What a group of a style does when its spawn table leaves a value out.</summary>
public static class GroupStyleDefaults
{
    public static float Spread(GroupStyle style) => 20f;

    public static float LeashDistance(GroupStyle style) => style == GroupStyle.Solo ? 100f : 150f;

    public static float AssistDistance(GroupStyle style) => style == GroupStyle.Solo ? 0f : 30f;

    public static bool AttacksOnSight(GroupStyle style) => style == GroupStyle.Solo;
}
