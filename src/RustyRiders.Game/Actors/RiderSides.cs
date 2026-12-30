using RustyWorlds.Actors;

namespace RustyRiders.Game.Actors;

/// <summary>
/// Combat sides for Rift Riders actors: <see cref="Player"/> and <see cref="Hostile"/> fight each other, while
/// <see cref="Target"/> (range wanderers and training dummies) is neutral so it can be struck without retaliating.
/// </summary>
internal static class RiderSides
{
    internal const string Player = "player";
    internal const string Hostile = "hostile";
    internal const string Target = "target";

    internal static Attitude Between(string side, string other) => (side, other) switch
    {
        (Player, Hostile) or (Hostile, Player) => Attitude.Hostile,
        (Target, _) or (_, Target) => Attitude.Neutral,
        _ when side == other => Attitude.Friendly,
        _ => Attitude.Neutral,
    };
}
