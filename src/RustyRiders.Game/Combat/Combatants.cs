using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Actors;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Combat;

/// <summary>A still training target backed by <see cref="Actors.LevelRoster"/>, standing where it was put.</summary>
internal sealed class TrainingDummy(ActorId actorId, DummyDefinition definition, MechanicsDefinition mechanics, Vector3 feet, Doing doing) : INamed
{
    private readonly Vector3 half = new(definition.Size[0] / 2, definition.Size[1] / 2, definition.Size[2] / 2);

    public string Name => definition.Name;
    internal Vector3 Feet { get; private set; } = feet;
    internal void PlaceAt(Vector3 feet) => Feet = feet;
    internal BodySize BodySize => new(MathF.Min(half.X, half.Z), half.Y * 2f);
    internal Doing Doing { get; } = doing;
    internal bool Dead { get; set; }
    internal ActorStats Stats { get; } = new(mechanics, definition.Stats, null);
    internal ActorId ActorId { get; } = actorId;
    internal ulong Entity => ActorId.Value;
    internal Vector3 Position => Feet + Vector3.UnitY * half.Y;
    internal bool Alive => !Dead && Stats.Health.ValueInt > 0;
    internal Transform Transform => new(Position, Quaternion.Identity, half * 2);
}
