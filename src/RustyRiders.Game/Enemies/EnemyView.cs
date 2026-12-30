using System.Numerics;
using Rusty.Engine;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Content;
using RustyWorlds.Actors;
using RustyWorlds.Noticing;

namespace RustyRiders.Game.Enemies;

/// <summary>
/// The enemies as their kinds' converted, animated models: each enemy has its own appearance and animation instance,
/// plays its kind's clip for what its authoritative <see cref="Doing"/> is doing (standing, walking, flinching/staggered),
/// samples the attack clip at its action's progress so the windup runs up to the strike, and a fallen enemy plays its
/// death once and stays where it fell. A kind without a model, or whose model or clips did not open, is drawn as its box.
/// Animation runs on the Engine's world time, so it holds with the world.
/// </summary>
internal sealed class EnemyView : IDisposable
{
    private const string ArtRoot = "art";
    private const ulong FirstObjectId = 4_000_000;
    private const ulong FirstAlertObjectId = 4_500_000; // overhead warning marker during Awareness.Uneasy (shots start at 4_900_000)
    // How fast an enemy must move for its walk to play (m/s), the crossfade between looping clips (s), and the share of
    // the attack clip after the strike that belongs to the commit (the rest is recovery).
    private const float Walking = .3f, Fade = .18f, CommitShare = .25f, UneasyIdleSpeed = 1.6f;

    private readonly IEngineContext engine;
    private readonly Dictionary<string, (RenderResource Model, float Scale)> models = [];
    private readonly Dictionary<string, (Appearance Normal, Appearance Uneasy, Appearance Windup)> boxes = [];
    private readonly Appearance uneasyMarker;
    private readonly Dictionary<ActorId, Body> bodies = [];
    private readonly List<Body> retired = [];
    private readonly List<string> problems = [];

    internal EnemyView(IEngineContext engine, EnemyCatalog catalog)
    {
        this.engine = engine;
        uneasyMarker = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, new Color(1f, 0.72f, 0.14f, 1f)));
        foreach (EnemyKind kind in catalog.Kinds)
        {
            float[] uneasyRgb =
            [
                float.Lerp(kind.Look.Color[0], kind.Look.WindupColor[0], 0.45f),
                float.Lerp(kind.Look.Color[1], kind.Look.WindupColor[1], 0.45f),
                float.Lerp(kind.Look.Color[2], kind.Look.WindupColor[2], 0.45f),
            ];
            boxes[kind.Id] = (Box(kind.Look.Color), Box(uneasyRgb), Box(kind.Look.WindupColor));
            if (kind.Look.Model is not { } model) continue;
            RenderResource? resource = null;
            try
            {
                resource = engine.Animation.OpenAnimatedMesh(new AnimatedMeshResourceRequest($"{ArtRoot}/{model.Glb}"));
                string[] clips = engine.Animation.ReadClips(resource).ToArray().Select(c => c.Id).ToArray();
                string[] wanted = [model.Clips.Idle, model.Clips.Walk, model.Clips.Attack, model.Clips.Hit, model.Clips.Death];
                if (wanted.FirstOrDefault(c => !clips.Contains(c)) is { } missing)
                    throw new InvalidOperationException($"has no clip '{missing}' (content/{EnemyCatalog.KindsPath} '{kind.Id}'); its clips: {string.Join(", ", clips)}");
                AnimatedMeshInfo info = engine.Animation.ReadMeshInfo(resource);
                models[kind.Id] = (resource, model.Height / MathF.Max(.01f, info.BoundsMax.Y - info.BoundsMin.Y));
            }
            catch (Exception error) when (error is EngineCallException or InvalidOperationException)
            {
                resource?.Dispose();
                problems.Add($"{kind.Id} model {model.Glb}: {error.Message}; drawn as a box");
            }
        }
    }

    internal IReadOnlyList<string> Problems => problems;

    /// <summary>Published object id for an enemy's overhead <see cref="Awareness.Uneasy"/> warning marker.</summary>
    internal static ulong AlertObjectId(ActorId actorId) => FirstAlertObjectId + actorId.Value;

    /// <summary>The living enemies and the fallen as they stand now; bodies of enemies gone from both are retired for disposal after the snapshot publishes.</summary>
    internal IEnumerable<AppearanceFact> Facts(IReadOnlyList<Enemy> living, IReadOnlyList<Enemy> fallen)
    {
        HashSet<ActorId> present = [.. living.Select(e => e.ActorId), .. fallen.Select(e => e.ActorId)];
        foreach (ActorId gone in bodies.Keys.Where(id => !present.Contains(id)).ToArray()) Retire(gone);
        List<AppearanceFact> facts = [];
        foreach (Enemy enemy in living.Concat(fallen))
        {
            ulong id = FirstObjectId + enemy.ActorId.Value;
            if (Model(enemy) is { } body)
            {
                EnemyModel look = enemy.Kind.Look.Model!;
                Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -enemy.Yaw + look.YawDegrees * MathF.PI / 180);
                facts.Add(new AppearanceFact(id, false, 0, new Transform(enemy.Feet + Vector3.UnitY * enemy.Doing.Rise, turn, new Vector3(body.Scale)),
                    body.Appearance, true, RenderLayer.Scene));
            }
            else if (enemy.Alive)
            {
                (Appearance normal, Appearance uneasy, Appearance windup) = boxes[enemy.Kind.Id];
                bool windingUp = enemy.Doing.Is is DoingIs.Warning or DoingIs.Committed;
                Appearance box = windingUp ? windup : enemy.Awareness == Awareness.Uneasy ? uneasy : normal;
                facts.Add(new AppearanceFact(id, false, 0, enemy.Transform, box, true, RenderLayer.Scene));
            }

            // Visible uneasy warning cue above both modelled and boxed residents before full combat awareness (Knows).
            if (enemy.Alive && enemy.Awareness == Awareness.Uneasy)
            {
                float share = Math.Clamp(enemy.AwarenessShare, 0f, 1f);
                float size = 0.16f + 0.12f * share;
                Vector3 at = enemy.Feet + Vector3.UnitY * (enemy.Body.Height + 0.45f + 0.14f * share);
                Quaternion spin = Quaternion.CreateFromAxisAngle(Vector3.UnitY, share * MathF.PI)
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 4f)
                    * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 4f);
                facts.Add(new AppearanceFact(AlertObjectId(enemy.ActorId), false, 0, new Transform(at, spin, new Vector3(size)),
                    uneasyMarker, true, RenderLayer.Scene));
            }
        }
        return facts;
    }

    /// <summary>Sets each modelled enemy's clip once its body is in the published snapshot, and disposes any retired bodies now absent from it.</summary>
    internal void Animate(IReadOnlyList<Enemy> living, IReadOnlyList<Enemy> fallen, CombatStrikes? combat)
    {
        FlushRetired();
        foreach (Enemy enemy in living.Concat(fallen))
        {
            if (!bodies.TryGetValue(enemy.ActorId, out Body? body)) continue;
            body.Instance ??= engine.Animation.CreateInstance(new(body.Appearance, FirstObjectId + enemy.ActorId.Value));
            EnemyModel look = enemy.Kind.Look.Model!;
            EnemyClips clips = look.Clips;
            if (!enemy.Alive)
            {
                Play(body, clips.Death, AnimationLoopMode.Once);
                continue;
            }
            DoingView doing = combat is not null
                ? combat.ViewOf(enemy.ActorId, enemy.Doing, enemy.Doing.Count)
                : DoingView.Idle;
            float progress = doing.PhaseProgress, strike = look.StrikeAt;
            float? sample = doing.Phase switch
            {
                ActionPhase.Windup => strike * progress,
                ActionPhase.Commit => strike + (1 - strike) * CommitShare * progress,
                ActionPhase.Recovery => strike + (1 - strike) * (CommitShare + (1 - CommitShare) * progress),
                _ => null,
            };
            if (sample is { } at)
            {
                // The attack clip starts once, then holds at the action's progress.
                Play(body, clips.Attack, AnimationLoopMode.Once);
                engine.Animation.SetPlayback(new(body.Instance, AnimationPlaybackKind.Sample, clips.Attack, AnimationLoopMode.Once, 1, 1, false, 0, false,
                    Math.Clamp(at, 0, 1)));
                continue;
            }
            Vector3 velocity = enemy.Motion.ControlledVelocity;
            bool walking = new Vector2(velocity.X, velocity.Z).Length() > Walking;
            if (enemy.HurtFor > 0 || enemy.Doing.Is is DoingIs.Flinch or DoingIs.Stagger) Play(body, clips.Hit, AnimationLoopMode.Once);
            else if (walking) Play(body, clips.Walk, AnimationLoopMode.Repeat);
            else Play(body, clips.Idle, AnimationLoopMode.Repeat, enemy.Awareness == Awareness.Uneasy ? UneasyIdleSpeed : 1f);
        }
    }

    /// <summary>Releases every body (a level ends after an empty snapshot was published).</summary>
    internal void Clear()
    {
        foreach (ActorId id in bodies.Keys.ToArray()) Retire(id);
        FlushRetired();
    }

    /// <summary>Retires every live body for safe disposal after the next snapshot drops them (mid-scene respawn).</summary>
    internal void RetireAll()
    {
        foreach (ActorId id in bodies.Keys.ToArray()) Retire(id);
    }

    public void Dispose()
    {
        Clear();
        uneasyMarker.Dispose();
        foreach ((RenderResource model, _) in models.Values) model.Dispose();
        foreach ((Appearance normal, Appearance uneasy, Appearance windup) in boxes.Values)
        {
            normal.Dispose();
            uneasy.Dispose();
            windup.Dispose();
        }
    }

    private Body? Model(Enemy enemy)
    {
        if (bodies.TryGetValue(enemy.ActorId, out Body? body)) return body;
        if (!models.TryGetValue(enemy.Kind.Id, out var model)) return null;
        body = new Body(engine.Animation.CreateAnimatedMeshAppearance(new AnimatedMeshAppearanceRequest(model.Model)), model.Scale);
        bodies[enemy.ActorId] = body;
        return body;
    }

    private void Play(Body body, string clip, AnimationLoopMode loop, float speed = 1f)
    {
        if (body.Clip == clip && MathF.Abs(body.Speed - speed) < 0.01f) return;
        engine.Animation.SetPlayback(new(body.Instance!, AnimationPlaybackKind.Play, clip, loop, speed, 1, true, Fade, true, 0));
        body.Clip = clip;
        body.Speed = speed;
    }

    private void Retire(ActorId id)
    {
        retired.Add(bodies[id]);
        bodies.Remove(id);
    }

    private void FlushRetired()
    {
        foreach (Body body in retired)
        {
            body.Instance?.Dispose();
            body.Appearance.Dispose();
        }
        retired.Clear();
    }

    private Appearance Box(float[] rgb) =>
        engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, Authored.Color(rgb)));

    private sealed class Body(Appearance appearance, float scale)
    {
        internal Appearance Appearance { get; } = appearance;
        internal float Scale { get; } = scale;
        internal AnimationInstance? Instance { get; set; }
        internal string? Clip { get; set; }
        internal float Speed { get; set; } = 1f;
    }
}
