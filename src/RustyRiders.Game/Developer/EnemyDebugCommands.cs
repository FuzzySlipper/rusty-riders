using Rusty.Engine.Debugging;
using RustyRiders.Game.Enemies;

namespace RustyRiders.Game.Developer;

/// <summary>Live-debug commands for Rift Riders' chase director (actor inspection lives on <c>people.*</c>).</summary>
internal sealed class EnemyDebugCommands(EnemyDirector enemies) : IDebugCommandModule
{
    [DebugCommand("riders.dev.chase", Description = "Developer override: set the world seconds left before the chase begins (0 brings the first wave now).")]
    public DebugCommandResult Chase(float seconds)
    {
        if (!enemies.Active) return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Not in a level.");
        if (!float.IsFinite(seconds) || seconds < 0) return DebugCommandResult.Failure(DebugCommandStatus.InvalidArguments, "Seconds must be 0 or more.");
        enemies.SetChase(seconds);
        return DebugCommandResult.Success($"Chase in {seconds} s.");
    }
}
