using System.Collections;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Enemies;

/// <summary>
/// Zero-allocation <see cref="IReadOnlyList{T}"/> view over the living enemies and current player as
/// <see cref="Walker"/> values, read live by <see cref="BodiesApart"/> whenever an enemy steps.
/// </summary>
internal sealed class EnemyCrowd(List<Enemy> enemies) : IReadOnlyList<Walker>
{
    private Walker? player;

    internal void SetPlayer(Walker? walker) => player = walker;

    public int Count => enemies.Count + (player.HasValue ? 1 : 0);

    public Walker this[int index] => index < enemies.Count ? Of(enemies[index]) : player!.Value;

    internal static Walker Of(Enemy enemy) => new(enemy.Entity, enemy.Feet, enemy.Yaw, enemy.Body, Down: !enemy.Alive);

    public IEnumerator<Walker> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return this[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
