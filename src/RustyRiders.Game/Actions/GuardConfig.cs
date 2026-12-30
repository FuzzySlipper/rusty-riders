using RustyRiders.Game.Content;
using RustyWorlds.Actors;

namespace RustyRiders.Game.Actions;

/// <summary>
/// Shared authored <see cref="GuardValues"/> configuration used by both opt-in guarding player weapons/wards
/// (<c>content/items/items.json</c>) and configured shielded enemy kinds (<c>content/enemies/kinds.json</c>).
/// </summary>
internal sealed record GuardConfig(
    float Rises = 0.13f,
    float Falls = 0.18f,
    float CountsFrom = 0.8f,
    float Least = 0.3f,
    float Covers = 60f,
    float Holds = 5f,
    float Grace = 0.6f,
    float Grows = 1.4f,
    float Breath = 100f,
    float CostPerBlow = 20f)
{
    internal void Validate(string path, string at)
    {
        Authored.Positive(path, $"{at}.rises", Rises);
        Authored.Positive(path, $"{at}.falls", Falls);
        Authored.Within(path, $"{at}.countsFrom", CountsFrom, 0.05f, 1f);
        Authored.AtLeast(path, $"{at}.least", Least, 0);
        Authored.Within(path, $"{at}.covers", Covers, 1f, 180f);
        Authored.AtLeast(path, $"{at}.holds", Holds, 0);
        Authored.AtLeast(path, $"{at}.grace", Grace, 0);
        Authored.Positive(path, $"{at}.grows", Grows);
        Authored.Positive(path, $"{at}.breath", Breath);
        Authored.AtLeast(path, $"{at}.costPerBlow", CostPerBlow, 0);
    }

    internal GuardValues ToGuardValues() => new()
    {
        Rises = Rises,
        Falls = Falls,
        CountsFrom = CountsFrom,
        Least = Least,
        Covers = Covers,
        Holds = Holds,
        Grace = Grace,
        Grows = Grows,
    };
}
