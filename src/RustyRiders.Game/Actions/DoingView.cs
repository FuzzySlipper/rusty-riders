using RustyWorlds.Actors;

namespace RustyRiders.Game.Actions;

/// <summary>
/// Thin read-only projection over an actor's authoritative <see cref="Doing"/> and active <see cref="ActionDefinition"/>
/// for animation and HUD readers (<see cref="Held.HeldView"/>, <see cref="Held.ArmsLead"/>, <see cref="Enemies.EnemyView"/>).
/// Holds no clock or mutable state of its own; <see cref="Doing"/> is the single truth.
/// </summary>
internal readonly record struct DoingView(
    ActionDefinition? Current,
    ActionPhase Phase,
    float PhaseProgress,
    float Elapsed,
    float Scale,
    ulong Started)
{
    internal static DoingView Idle { get; } = new(null, ActionPhase.Ready, 0f, 0f, 1f, 0UL);

    internal bool Busy => Phase != ActionPhase.Ready;

    /// <summary>Projects an actor's live <see cref="Doing"/> state onto authored phase progress.</summary>
    internal static DoingView From(Doing? doing, ActionDefinition? definition, float scale, ulong started)
    {
        if (doing is null || !doing.IsActing || definition is null || doing.Attack is not { } attack)
            return new DoingView(null, ActionPhase.Ready, 0f, 0f, 1f, started);

        float safeScale = scale > 1e-4f ? scale : 1f;
        float elapsed = MathF.Max(0f, doing.Into);

        // Lunging enemies use their authored Lunge BlowTimes (which include Back + Holds, Strike, Recovery).
        if (attack.Lunge is not null)
        {
            return doing.Is switch
            {
                DoingIs.Warning or DoingIs.Committed => new DoingView(definition, ActionPhase.Windup,
                    Math.Clamp(elapsed / MathF.Max(0.001f, attack.WindUp + doing.Longer), 0f, 1f), elapsed, safeScale, started),
                DoingIs.Strike => new DoingView(definition, ActionPhase.Commit, Math.Clamp(doing.Over, 0f, 1f), elapsed, safeScale, started),
                DoingIs.Recovery => new DoingView(definition, ActionPhase.Recovery, Math.Clamp(doing.Over, 0f, 1f), elapsed, safeScale, started),
                _ => new DoingView(null, ActionPhase.Ready, 0f, 0f, 1f, started),
            };
        }

        // Standard actions and casts map Doing.Into cleanly across authored Windup / Commit / Recovery scaled by action-time.
        float windup = definition.Timing.Windup * safeScale + doing.Longer;
        float commit = definition.Timing.Commit * safeScale;
        float recovery = definition.Timing.Recovery * safeScale;

        if (elapsed < windup)
            return new DoingView(definition, ActionPhase.Windup, windup > 1e-4f ? Math.Clamp(elapsed / windup, 0f, 1f) : 1f, elapsed, safeScale, started);
        if (elapsed < windup + commit)
            return new DoingView(definition, ActionPhase.Commit, commit > 1e-4f ? Math.Clamp((elapsed - windup) / commit, 0f, 1f) : 1f, elapsed, safeScale, started);
        return new DoingView(definition, ActionPhase.Recovery, recovery > 1e-4f ? Math.Clamp((elapsed - windup - commit) / recovery, 0f, 1f) : 1f, elapsed, safeScale, started);
    }
}
