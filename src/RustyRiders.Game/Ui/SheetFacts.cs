using Rusty.Engine;
using RustyRiders.Game.Mechanics;

namespace RustyRiders.Game.Ui;

/// <summary>The character sheet's facts: attributes, derived stats with what they are made of, and resistances with their icons.</summary>
internal static class SheetFacts
{
    internal static uint Write(UiValueBuilder values, ActorStats stats)
    {
        MechanicsDefinition m = stats.Mechanics;
        uint[] attributes = m.Attributes.Select(a => values.Object(
            ("name", values.String(a.Name)),
            ("value", values.Number(stats.Stat(a.Id).Value)))).ToArray();
        uint[] derived = m.Derived.Select(d =>
        {
            var e = stats.Explain(d.Id);
            string detail = FormattableString.Invariant($"{e.Base:0.##} base {(e.AfterAdditions - e.Base >= 0 ? "+" : "−")} {Math.Abs(e.AfterAdditions - e.Base):0.##}")
                + (Math.Abs(e.AfterScaling - e.AfterAdditions) > 1e-6 ? FormattableString.Invariant($" × → {e.AfterScaling:0.##}") : "");
            return values.Object(
                ("name", values.String(d.Name)),
                ("value", values.Number(e.Value)),
                ("detail", values.String(detail)));
        }).ToArray();
        uint[] resistances = m.DamageKinds.Select(k => values.Object(
            ("name", values.String(k.Name)),
            ("icon", values.String(k.Icon)),
            ("value", values.Number(stats.Resistance(k.Id))))).ToArray();
        return values.Object(
            ("attributes", values.Array(attributes)),
            ("derived", values.Array(derived)),
            ("resistances", values.Array(resistances)));
    }
}
