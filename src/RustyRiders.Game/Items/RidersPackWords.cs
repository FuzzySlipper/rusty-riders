using System.Globalization;
using RustyRiders.Game.Mechanics;
using RustyWorlds.Handling;
using RustyWorlds.Hotbars;
using RustyWorlds.Presentation;
using RidersItemDefinition = RustyRiders.Game.Items.ItemDefinition;
using RidersItemKind = RustyRiders.Game.Items.ItemKind;

namespace RustyRiders.Game.Items;

/// <summary>
/// Rift Riders' <see cref="IPackWords"/> adapter for <see cref="PackPage"/> (<c>worlds-pack.ts</c>): supplies titles,
/// item names, content icon paths (<c>ui/icons/&lt;icon&gt;.png</c>), stat/consumable blurbs, pack slot load bars,
/// worn-gear summaries, and hotbar corner labels.
/// </summary>
internal sealed class RidersPackWords(
    Inventory inventory,
    MechanicsDefinition mechanics,
    Func<string?> requestedWeaponId,
    Func<Hotbar?> hotbar,
    Func<Arranging?> arranging,
    Func<string, string?> titleOf) : IPackWords
{
    public string Title(Search search, bool own) =>
        own ? "Your pack"
        : search.Showing is string thing ? titleOf(thing) ?? "Supply cache"
        : "Container";

    public string Call(in SearchLine line) => inventory.Goods.RidersOf(line.Lot.Item).Name;

    public string? Picture(in SearchLine line) =>
        PictureOf(inventory.Goods.RidersOf(line.Lot.Item));

    internal static string PictureOf(RidersItemDefinition item) => $"ui/icons/{item.Icon}.png";

    public string About(in SearchLine line)
    {
        RidersItemDefinition item = inventory.Goods.RidersOf(line.Lot.Item);
        switch (item.Kind)
        {
            case RidersItemKind.Weapon when item.Weapon is { } weapon:
            {
                bool held = string.Equals(requestedWeaponId(), item.Id, StringComparison.Ordinal);
                if (held && weapon.TwoHanded) return "In hand · two-handed";
                if (held) return "In hand";
                return weapon.TwoHanded ? "Two-handed" : "Weapon";
            }
            case RidersItemKind.Armour when item.Armour is { } armour:
                return DescribeArmour(armour);
            case RidersItemKind.Consumable when item.Consumable is { } consumable:
                return DescribeConsumable(consumable);
            case RidersItemKind.Ammo when item.Ammo is { } ammo:
                return $"+{ammo.Amount} {TrackName(ammo.Track)}";
            case RidersItemKind.Supply when item.Supply is { } supply:
                return $"+{supply.Value} haul";
            default:
                return "";
        }
    }

    public string Holds(Search search, bool own) =>
        own ? FormattableString.Invariant($"{inventory.SlotsUsed} of {inventory.Slots} slots") : "";

    public (double Has, double Most)? Load(Search search, bool own) =>
        own ? (inventory.SlotsUsed, inventory.Slots) : null;

    public string Mark(Search search, bool own, int place)
    {
        if (!own || hotbar() is not { } bar || place >= bar.OfThePack) return "";
        if (bar.IsTaken(place + 1) && arranging() is { } fills)
            return $"{place + 1} {fills.Says(0, place + 1)}";
        return (place + 1).ToString(CultureInfo.InvariantCulture);
    }

    public IReadOnlyList<string> Wears(Search search)
    {
        IReadOnlyList<RidersItemDefinition> worn = inventory.Worn;
        if (worn.Count == 0) return ["No armour worn"];
        Dictionary<string, float> totals = new(StringComparer.Ordinal);
        for (int i = 0; i < worn.Count; i++)
            foreach (StatAddition add in worn[i].Armour!.Adds)
                totals[add.Stat] = totals.GetValueOrDefault(add.Stat) + add.Amount;
        List<string> lines = new(totals.Count);
        foreach ((string stat, float amount) in totals)
            lines.Add(FormatStatAddition(stat, amount));
        return lines;
    }

    private string DescribeArmour(ArmourDefinition armour) =>
        string.Join(", ", armour.Adds.Select(add => FormatStatAddition(add.Stat, add.Amount)));

    private string DescribeConsumable(ConsumableDefinition consumable)
    {
        List<string> parts = [];
        if (consumable.Restore is { } restore)
            parts.Add($"+{restore.Amount} {TrackName(restore.Track)}");
        foreach (string effectId in consumable.Effects ?? [])
            parts.Add(mechanics.Effect(effectId)?.Name ?? effectId);
        return string.Join(", ", parts);
    }

    private string TrackName(string id) =>
        mechanics.Tracks.FirstOrDefault(t => t.Id == id)?.Name ?? id;

    private string FormatStatAddition(string stat, float amount)
    {
        if (stat.StartsWith("resistance.", StringComparison.Ordinal))
        {
            string kindId = stat["resistance.".Length..];
            string label = mechanics.DamageKind(kindId)?.Name ?? kindId;
            return FormattableString.Invariant($"{label} resist {(amount >= 0 ? "+" : "")}{MathF.Round(amount * 100f):0}%");
        }
        string statName = mechanics.Attributes.FirstOrDefault(a => a.Id == stat)?.Name
            ?? mechanics.Derived.FirstOrDefault(d => d.Id == stat)?.Name
            ?? stat;
        return FormattableString.Invariant($"{statName} {(amount >= 0 ? "+" : "")}{amount:0.##}");
    }
}
