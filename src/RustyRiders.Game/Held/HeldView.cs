using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Debugging;
using Rusty.Engine.FirstPerson;
using RustyRiders.Game.Actions;
using RustyRiders.Game.Art;
using RustyRiders.Game.Content;
using RustyWorlds.Actors;
using RustyWorlds.Holding;
using ActorHands = RustyWorlds.Actors.Hands;

namespace RustyRiders.Game.Held;

/// <summary>
/// What the two hands hold, drawn on the viewmodel layer: each hand's look read side-effect-free from
/// <see cref="HeldHands"/>, driven on real <see cref="Doing"/> phases through <see cref="HeldTimeline"/> (for clip-led
/// arms) or Engine tween timelines (for weapon-led looks), and offset by <see cref="BodyMotion"/> gait, landing dip and
/// blow jolts. Also hosts the developer motion viewer, which shows any look in a hand, holds a key's pose, plays an
/// action at a speed or shows a moment of it.
/// </summary>
internal sealed class HeldView : IDisposable
{
    internal const int MainHand = 0, OffHand = 1;
    private const string ArtRoot = "art";
    // How far around a grip its inspection view frames (metres).
    private const float GripFrame = .35f;
    // The overlay set the developer grip check publishes its landmark pairs in.
    internal const string LandmarkSet = "held.landmarks";

    private readonly IEngineContext engine;
    private readonly HeldCatalog held;
    private readonly ConvertedArt art;
    private readonly List<Appearance> boxes = [];
    // Each look's appearance and its opened model (none when it is drawn as its box).
    private readonly Dictionary<string, (Appearance Appearance, ArtMesh? Mesh)> looks = [];
    private readonly HeldHand[] hands;
    private readonly ArmsSlot arms;
    private readonly GripLandmarks grips;
    private readonly List<(int Hand, FeedbackKind Kind)> felt = [];
    private (int Hand, string Look, HeldPose? Pose)? viewing;
    // The main hand's look is held in both hands.
    private bool twoHanded;
    private (ActionDefinition Action, int Key)? viewingKey;
    private readonly ArmsLead lead = new();
    // Whether the arms are in the published snapshot, so their clip pose can be sampled (a scene change clears it).
    private bool armsPublished = true;
    // The off hand holds no weapon of its own, so it never acts (it holds a two-handed weapon's off grip, or nothing).
    private static readonly DoingView Idle = DoingView.Idle;
    // Where the main hand holds its look this update while the arms are clip-led (it rides the hand), or null.
    private (Vector3 Grip, Quaternion Look)? ridden;
    // The main hand's action and its world seconds when the hand was last ridden (what the blade bake reads it against).
    private (ActionDefinition? Action, float Elapsed, float Scale) riddenAt;
    // Whether the clip leading the arms now moves the left hand too (an empty left hand then plays it).
    private bool leftLed;

    /// <param name="firstObject">The published object id of the main hand's look; the off hand's and the arms' two are the next three.</param>
    internal HeldView(IEngineContext engine, HeldCatalog held, ulong firstObject)
    {
        this.engine = engine;
        this.held = held;
        art = new ConvertedArt(engine, ArtRoot);
        hands = [new(engine, firstObject), new(engine, firstObject + 1)];
        arms = new ArmsSlot(engine, held, firstObject + 2);
        grips = new GripLandmarks(engine.Graphics, LandmarkSet);
        foreach (HeldLookDefinition look in held.Looks)
            looks[look.Id] = look.Model is { } model && art.Model(model.Glb) is { } mesh ? (mesh.Appearance, mesh) : (Box(look.Box), null);
    }

    internal HeldCatalog Catalog => held;

    /// <summary>Converted models that could not be opened (their looks are drawn as boxes) and arms rigs that did not open.</summary>
    internal IReadOnlyList<string> Problems => [.. art.Problems, .. arms.Problems];

    /// <summary>How many developer feedback punches each hand has active.</summary>
    internal (int Main, int Off) Felt => (hands[MainHand].Layers.Count, hands[OffHand].Layers.Count);

    /// <summary>Each hand's <see cref="BodyMotion"/> offset (metres) and live <see cref="HeldHands"/> transition phase.</summary>
    internal ((Vector3 Motion, HeldPhase Phase) Main, (Vector3 Motion, HeldPhase Phase) Off) Swaying =>
        ((hands[MainHand].MotionOffset.Position, hands[MainHand].Sample.Phase),
         (hands[OffHand].MotionOffset.Position, hands[OffHand].Sample.Phase));

    /// <summary>The clip frame last led onto the arms, if clip-led.</summary>
    internal ArmClipFrame? ActiveClipFrame => arms.Drawn.Clip.Playing;

    /// <summary>The rig profile drawing the arms now.</summary>
    internal string Rig => arms.Id;

    /// <summary>The look a hand holds, and whether it holds it by a solved grip on the drawing rig.</summary>
    internal string Holding(int hand)
    {
        if (hand == OffHand && twoHanded) return $"{hands[MainHand].Look}, both hands";
        return held.Look(hands[hand].Look) is { } look && look.Solved.ContainsKey(Rig) ? $"{look.Id}, solved grip" : hands[hand].Look;
    }

    /// <summary>The arms as drawn now: wrist shortfall, arm lengths and the measured hand frames.</summary>
    internal FirstPersonArms DrawnArms => arms.Drawn;

    /// <summary>How far each wrist was drawn from its grip (see <see cref="FirstPersonArms.Shortfall"/>).</summary>
    internal (float Main, float Off) ArmsShortfall => arms.Drawn.Shortfall;

    /// <summary>Developer arms comparison: draws the arms by another rig profile (see <see cref="ArmsSlot.Show"/>).</summary>
    internal string? ShowRig(string id) => arms.Show(id);

    /// <summary>
    /// The hands' looks as published (camera space, viewmodel layer): side-effect-free projection over
    /// <see cref="HeldHands"/>, <see cref="Doing"/> (via <see cref="HeldTimeline"/>), and <see cref="BodyMotion"/>.
    /// </summary>
    internal IEnumerable<AppearanceFact> Facts(
        HeldHands heldHands,
        Func<string?, string> lookOf,
        bool twoHanded,
        bool visible,
        Doing? doing,
        DoingView user,
        HandOffset rightMotion,
        HandOffset leftMotion)
    {
        HeldSample rightSample = heldHands.Sample(ActorHands.Right, doing);
        HeldSample leftSample = heldHands.Sample(ActorHands.Left, doing);
        hands[MainHand].Sample = rightSample;
        hands[OffHand].Sample = leftSample;
        hands[MainHand].MotionOffset = rightMotion;
        hands[OffHand].MotionOffset = leftMotion;
        hands[MainHand].Look = lookOf(rightSample.Shown);
        hands[OffHand].Look = lookOf(leftSample.Shown);
        if (viewing is { } viewed) hands[viewed.Hand].Look = viewed.Look;

        // A look held in both hands takes the off hand while shown.
        this.twoHanded = viewing is { } shownLook
            ? shownLook.Hand == MainHand && held.Look(shownLook.Look)!.Grips.Off is not null
            : twoHanded;

        if (armsPublished) Lead(doing, user, in rightSample, in rightMotion);
        else ridden = null; // sampled again once this snapshot is published

        for (int h = 0; h < hands.Length; h++)
        {
            if (Empty(h)) continue;
            HeldLookDefinition look = held.Look(hands[h].Look)!;
            HeldPose pose = viewing is { } view && view.Hand == h && Viewed() is { } shown ? shown : Placed(h);
            (Vector3 at, Quaternion turn) = h == MainHand && ridden is { } hold ? Held(look, hold) : Drawn(look, pose, h == OffHand);
            bool drawn = (viewing is { } v && v.Hand == h)
                || (h == MainHand ? rightSample.Visible : leftSample.Visible && !this.twoHanded);
            yield return new AppearanceFact(hands[h].Object, false, 0, new Transform(at, turn, Fit(look).Scale),
                looks[look.Id].Appearance, visible && drawn, RenderLayer.Viewmodel);
        }
        // The body leans with a blow: the arms move by both hands' motions together (two blows at once lean as their sum;
        // the arms' own reach then keeps each hand on its grip).
        arms.Drawn.Lean = Keyed(MainHand).Lean + Keyed(OffHand).Lean;
        // A clip-led main hand reaches for nothing; while the arms fade it reaches the blend.
        if (arms.Drawn.Clip.Led < 1) arms.Drawn.Aim(Aim(MainHand), Aim(OffHand));
        yield return arms.Drawn.Fact(visible);
        if (arms.Retired is { } retired) yield return retired;
    }

    /// <summary>World seconds admitted, on which clip-led arms play and fade.</summary>
    internal void Step(float seconds) => lead.Step(seconds);

    // Clip-led arms (Engine FirstPersonArms.Lead): driven by HeldTimeline.ClipAt on the real Doing timeline (or idle
    // loop at rest), carried to the rig's framing plus BodyMotion.RightHand and HeldHands' smooth lower/raise dip.
    private void Lead(Doing? doing, DoingView user, in HeldSample rightSample, in HandOffset rightMotion)
    {
        MotionClips? clips = MainClips();
        ArmClipFrame? frame = lead.Frame(clips, doing, user);
        string? activeId = doing?.Of(ActorHands.Right).Attack?.Name ?? user.Current?.Id;
        leftLed = clips is not null && activeId is not null && clips.MovesLeft(activeId);
        arms.Drawn.Lead(frame, lead.Take());
        if (frame is null)
        {
            arms.Drawn.Carry = held.Clips.Carry(Rig);
            arms.Drawn.CarryTurn = Quaternion.Identity;
        }
        else
        {
            (Vector3 swapMove, Vector3 swapTurn) = SwapOffset(rightSample.LoweredEased);
            arms.Drawn.Carry = held.Clips.Carry(Rig) + rightMotion.Position + swapMove;
            arms.Drawn.CarryTurn = HeldFrames.Turn(rightMotion.Rotation + swapTurn);
        }
        ridden = null;
        float elapsed = doing is not null && HeldTimeline.TryPhaseTiming(doing, ActorHands.Right, out _, out float realElapsed, out _)
            ? realElapsed
            : user.Elapsed;
        riddenAt = (user.Current, elapsed, user.Scale);
        if (arms.Drawn.Clip.Led > 0) ridden = arms.Drawn.Ride(Aim(MainHand));
    }

    // The clips the main hand's look plays on the drawing rig, or null where it is weapon-led (and in the motion viewer).
    private MotionClips? MainClips() =>
        viewing is null && held.Look(hands[MainHand].Look) is { } look ? held.Clips.For(Rig, look.Motion) : null;

    /// <summary>
    /// Once the looks are in the published snapshot: starts a weapon-led hand's motion as its action starts, settles a
    /// hand back to rest when its action is cut short, runs developer preview punches, and reaches the arms.
    /// </summary>
    internal void Animate(Doing? doing, DoingView main)
    {
        armsPublished = true;
        DoingView[] users = [main, Idle];
        for (int h = 0; h < hands.Length; h++)
        {
            HeldHand hand = hands[h];
            DoingView user = users[h];
            if (hand.Tween is { } playing)
            {
                // Only an action's own motion is cut short (a settle and the viewer's playback start no action: 0).
                bool cutShort = playing.Started != 0 && playing.Started == user.Started && user.Current is null;
                if (playing.Look != hand.Look) hand.Cancel();
                else if (cutShort && hand.Running) hand.Begin(held.Motion.Settle(hand.Offset()), TweenClock.World);
            }
            if (viewing is not null) continue;
            // A clip-led main hand's look rides the hand: no weapon tween moves it; HeldHands owns lowering/raising.
            if (h == MainHand && MainClips() is { } clips && (user.Current is not { } current || ArmsLead.Plays(clips, current)))
            {
                hand.Cancel();
                hand.StartedSeen = user.Started;
                continue;
            }
            if (user.Started == hand.StartedSeen || user.Current is not { } action || hand.Look == "")
            {
                hand.StartedSeen = user.Started;
                continue;
            }
            hand.StartedSeen = user.Started;
            HeldLookDefinition look = held.Look(hand.Look)!;
            bool offHand = h == OffHand;
            float elapsed = h == MainHand && doing is not null && HeldTimeline.TryPhaseTiming(doing, ActorHands.Right, out _, out float realElapsed, out _)
                ? realElapsed
                : user.Elapsed;
            TweenSegment[] timeline = held.Motion.Timeline(held.Motion.Motions[look.Motion], action, pose => Drawn(look, pose, offHand),
                user.Scale, from: hand.Offset());
            hand.Begin(timeline, TweenClock.World, elapsed, action, user.Started, user.Scale);
        }
        Punch();
        Reach();
    }

    /// <summary>Reaches the arms for both hands' grips where their looks are drawn now, each hand closed as its motion says.</summary>
    internal void Reach()
    {
        arms.Published();
        arms.Drawn.Reach(Aim(MainHand), Aim(OffHand));
        if (held.Look(hands[MainHand].Look) is { } shown)
            grips.Publish(shown.Landmarks, shown.Grips.Main, hands[MainHand].Object, Fit(shown), arms.Drawn, twoHanded, held.Arms.Landmarks);
        if (held.Look(hands[MainHand].Look) is { } look) PublishHaft(look);
    }

    // Every main digit joint against the look's main grip point, its offset along the look's axes (riders.dev.hands.haft).
    private string haftKey = "";
    internal LandmarkReadResult Haft => engine.Graphics.ReadLandmarks("held.haft");
    private void PublishHaft(HeldLookDefinition shown)
    {
        Transform fit = Fit(shown);
        string key = string.Join("|", shown.Id, hands[MainHand].Object, arms.Drawn.Object, fit.Translation, fit.Rotation, fit.Scale, shown.Grips.Main);
        if (key == haftKey) return;
        haftKey = key;
        Quaternion unturn = Quaternion.Inverse(fit.Rotation);
        Vector3 point = Vector3.Transform(shown.Grips.Main - fit.Translation, unturn) / fit.Scale;
        Landmark at = Landmark.At(OverlayPlace.Model(hands[MainHand].Object), point, default, unturn);
        HandRig main = arms.Drawn.Hand(false);
        List<LandmarkPair> pairs = [];
        foreach (Digit digit in new[] { Digit.Thumb, Digit.Index, Digit.Middle, Digit.Ring, Digit.Pinky })
            for (int j = 0; j < 3; j++) pairs.Add(LandmarkPair.Distance($"{digit}{j + 1}", main.Joint(digit, j), at, 1));
        engine.Graphics.PublishOverlaySet(new("held.haft", Array.Empty<OverlayItem>(), [.. pairs]));
    }

    /// <summary>
    /// The developer grip check (<see cref="GripLandmarks"/>): the main hand's look and its landmark pairs as the Engine
    /// last measured them on the drawn hands.
    /// </summary>
    internal (string Look, LandmarkReadResult Measured) Grips => (hands[MainHand].Look, grips.Read());

    /// <summary>
    /// Where the main hand's look rides a clip-led hand as last drawn (camera space): its grip and its tip, the end of its
    /// length farthest from the grip, and the look's turn; with the hand's action and its world seconds then. Null while
    /// weapon-led.
    /// </summary>
    internal (Vector3 Grip, Vector3 Tip, Quaternion Look, ActionDefinition? Action, float Elapsed, float Scale)? Blade()
    {
        if (ridden is not { } hold) return null;
        HeldLookDefinition look = held.Look(hands[MainHand].Look)!;
        Vector3 size = look.Box.Size, main = look.Grips.Main;
        int axis = size.X >= size.Y && size.X >= size.Z ? 0 : size.Y >= size.Z ? 1 : 2;
        float half = (look.Model?.Length ?? size[axis]) / 2;
        Vector3 tip = Vector3.Zero;
        tip[axis] = main[axis] > 0 ? -half : half;
        return (hold.Grip, hold.Grip + Vector3.Transform(tip - main, hold.Look), hold.Look, riddenAt.Action, riddenAt.Elapsed, riddenAt.Scale);
    }

    /// <summary>
    /// A hand feels its action land: a punch layered over its motion. Started once its motion for this update has
    /// started (an action can start and land in one update, and the motion's start would end an earlier punch).
    /// </summary>
    internal void Feel(int hand, FeedbackKind kind) => felt.Add((hand, kind));

    /// <summary>Ends every motion (a level or the kit changes).</summary>
    /// <summary>
    /// A scene change has published a snapshot without the arms: their clip pose is not sampled until the next
    /// snapshot, which draws them again, has been published.
    /// </summary>
    internal void Unpublished() => armsPublished = false;

    internal void Reset()
    {
        felt.Clear();
        ridden = null;
        foreach (HeldHand hand in hands)
        {
            hand.Cancel();
            hand.MotionOffset = HandOffset.None;
        }
        viewing = null;
        viewingKey = null;
    }

    /// <summary>The look a hand shows now: the motion viewer's, or what it holds.</summary>
    internal string Shown(int hand) => hands[hand].Look;

    /// <summary>The hand and look the motion viewer shows, if it is on.</summary>
    internal (int Hand, string Look)? Viewing => viewing is { } v ? (v.Hand, v.Look) : null;

    /// <summary>Developer motion viewer: shows a look in a hand in place of what it holds, at rest; null returns to play.</summary>
    internal void View(int hand, string? look)
    {
        foreach (HeldHand each in hands)
            each.Cancel();
        viewing = look is null ? null : (hand, look, null);
        viewingKey = null;
    }

    /// <summary>Developer motion viewer: holds the shown look at one of an action's keys, as the key is now; -1 holds rest.</summary>
    internal void HoldKey(ActionDefinition action, int key)
    {
        if (viewing is not { } view) return;
        hands[view.Hand].Cancel();
        viewing = view with { Pose = null };
        viewingKey = key < 0 ? null : (action, key);
    }

    /// <summary>Developer motion viewer: holds the shown look in a pose exactly (no tween), or at rest for null.</summary>
    internal void Hold(HeldPose? pose)
    {
        if (viewing is not { } view) return;
        hands[view.Hand].Cancel();
        viewing = view with { Pose = pose };
        viewingKey = null;
    }

    /// <summary>
    /// Developer motion viewer: plays an action's motion on the shown look from rest at a speed, in real time (the
    /// world holds while the player stands still), or with <paramref name="at"/>, shows it paused at that moment.
    /// The look must already be published at rest.
    /// </summary>
    internal void Play(ActionDefinition action, float speed, float? at = null)
    {
        if (viewing is not { } view) return;
        viewing = view with { Pose = null };
        viewingKey = null;
        HeldLookDefinition look = held.Look(view.Look)!;
        TweenSegment[] timeline = held.Motion.Timeline(held.Motion.Motions[look.Motion], action, pose => Drawn(look, pose, view.Hand == OffHand), speed: speed);
        TweenHandle handle = hands[view.Hand].Begin(timeline, TweenClock.Realtime, action: action, speed: speed);
        if (at is not { } seconds) return;
        engine.Tween.Control(new TweenControlRequest(handle, TweenControl.Pause));
        engine.Tween.Control(TweenControlRequest.Seek(handle, seconds));
    }

    /// <summary>
    /// Where a hand's look is drawn now (camera space): the viewer's held pose, or rest under the offset its playing
    /// motion shows where the Engine reports it has got to.
    /// </summary>
    internal (Vector3 At, Quaternion Turn) Now(int hand)
    {
        HeldLookDefinition look = held.Look(hands[hand].Look)!;
        if (viewing is { } view && view.Hand == hand && Viewed() is { } pose) return Drawn(look, pose, hand == OffHand);
        if (hand == MainHand && ridden is { } hold) return Held(look, hold);
        (Vector3 at, Quaternion turn) = Drawn(look, Placed(hand), hand == OffHand);
        (Vector3 move, Quaternion offset) = hands[hand].Offset();
        return (at + move, Quaternion.Normalize(turn * offset));
    }

    /// <summary>
    /// Each hand's grip where its look is drawn now, as Engine inspection targets (camera space, framed from the side
    /// along the look's turn): <c>main-grip</c> and <c>off-grip</c>, which the developer shell's views frame.
    /// </summary>
    internal IReadOnlyList<InspectionTarget> Targets()
    {
        List<InspectionTarget> targets = [];
        foreach (var (hand, id) in new[] { (MainHand, "main-grip"), (OffHand, "off-grip") })
        {
            HandAim aim = Aim(hand);
            targets.Add(new(id, OverlayPlace.Camera, aim.Grip) { Rotation = aim.Look, Radius = GripFrame, Framing = "side" });
        }
        return targets;
    }

    public void Dispose()
    {
        arms.Dispose();
        art.Dispose();
        foreach (Appearance box in boxes) box.Dispose();
    }

    // A hand's grip where its look is drawn now (camera space) and the look's turn there; or another point of the look
    // (look space), such as its off grip.
    private (Vector3 Grip, Quaternion Look) Grip(int hand, Vector3? point = null)
    {
        HeldLookDefinition look = held.Look(hands[hand].Look)!;
        Transform fit = Fit(look);
        (Vector3 at, Quaternion turn) = Now(hand);
        // The drawn model is the look turned by its fit, so the look's own turn is the drawn turn less the fit's.
        Quaternion lookTurn = Quaternion.Normalize(turn * Quaternion.Inverse(fit.Rotation));
        return (at + Vector3.Transform((point ?? look.Grips.Main) - fit.Translation, lookTurn), lookTurn);
    }

    // How closed a hand is now (-1 open, 0 its grip, 1 squeezed), how far its motion leans the arms and where its
    // elbow bends toward (camera space, mirrored for the off hand): the viewer's held key, or the playing action's keys
    // where the Engine reports its tween has got to. The off hand on a look held in both hands reads the main hand's keys
    // for the off hand, as they are.
    private HandKeying Keyed(int index)
    {
        Vector3 Side(Vector3 point) => index == OffHand ? HeldFrames.Mirror(point) : point;
        Vector3 pole = Side(held.Arms.Pole);
        if (index == OffHand && twoHanded)
            return Keyed(MainHand, k => new(k.OffGrip, Vector3.Zero, k.OffElbow ?? pole), pole);
        return Keyed(index, k => new(k.Grip, k.Shoulder is { } lean ? Side(lean) : Vector3.Zero, k.Elbow is { } elbow ? Side(elbow) : pole), pole);
    }

    // A hand's keys read by read, at the viewer's held key or where its playing action has got to; at rest, idle.
    private HandKeying Keyed(int index, Func<MotionKey, HandKeying> read, Vector3 pole)
    {
        HeldHand hand = hands[index];
        HandKeying idle = new(0, Vector3.Zero, pole);
        if (viewing is { } view && view.Hand == index && viewingKey is { } key)
            return Keys(view.Look, key.Action) is { } keys && key.Key < keys.Length ? read(keys[key.Key]) : idle;
        if (hand.ActionTime() is not { } time || hand.Action is not { } action || Keys(hand.Look, action) is not { } track) return idle;
        return HeldTimelines.Keyed(engine.Tween, track, HeldMotionCatalog.Timing(action), time, read, idle, held.Motion.SettleEase);
    }

    // What a hand reaches for now: its look's grip and turn, the look's own hold, and its motion's closure and elbow. The
    // off hand on a look held in both hands reaches the main look's off grip, held as the look says (not mirrored).
    private HandAim Aim(int index)
    {
        (float closure, _, Vector3 elbow) = Keyed(index);
        // An empty off hand rests out of the view, unless the clip leading the arms moves it too (reach 0: it plays it).
        if (index == OffHand && !twoHanded && Empty(OffHand))
            return new(held.Arms.Rest.Grip, HeldFrames.Turn(held.Arms.Rest.Turn), null, 0, elbow,
                Reach: leftLed && arms.Drawn.Clip.Led > 0 ? 0 : 1);
        if (index == OffHand && twoHanded)
        {
            HeldLookDefinition main = held.Look(hands[MainHand].Look)!;
            (Vector3 offGrip, Quaternion mainTurn) = Grip(MainHand, main.Grips.Off!);
            return new(offGrip, mainTurn, main.Grips.OffHand, closure, elbow, HoldMirrored: false, main.Shape?.Off);
        }
        (Vector3 grip, Quaternion look) = Grip(index);
        HeldLookDefinition own = held.Look(hands[index].Look)!;
        SolvedGrip? solved = index == MainHand || !twoHanded ? own.Solved.GetValueOrDefault(Rig) : null;
        return new(grip, look, own.Grips.Hand, closure, elbow, Shape: solved is not null ? null : own.Shape?.Main, Solved: solved,
            ShapeClip: index == MainHand && held.Clips.ShapesHand(Rig));
    }

    // Whether a hand holds no look (the off hand, but for the motion viewer).
    private bool Empty(int hand) => hands[hand].Look == "";

    private MotionKey[]? Keys(string look, ActionDefinition action) => held.Motion.Motions[held.Look(look)!.Motion].Track(action.Id);

    // Where a hand's look is published: at rest plus BodyMotion offset and HeldHands lower/raise dip (the viewer stays at rest).
    private HeldPose Placed(int hand)
    {
        if (viewing is { } view && view.Hand == hand)
            return held.Motion.Motions[held.Look(hands[hand].Look)!.Motion].Poses[HeldMotion.Rest];
        HandOffset motion = hands[hand].MotionOffset;
        (Vector3 swapMove, Vector3 swapTurn) = SwapOffset(hands[hand].Sample.LoweredEased);
        return new HeldPose(motion.Position + swapMove, motion.Rotation + swapTurn);
    }

    private (Vector3 Move, Vector3 Turn) SwapOffset(float loweredEased) =>
        loweredEased > 0f
            ? (new Vector3(0f, -held.Holding.LowerDropMetres * loweredEased, 0f),
               new Vector3(held.Holding.LowerPitchDegrees * loweredEased, 0f, 0f))
            : (Vector3.Zero, Vector3.Zero);

    // The pose the viewer holds: the held key's, as its track says now (rest once the key is gone), or the pose it was given.
    private HeldPose? Viewed()
    {
        if (viewing is not { } view) return null;
        if (viewingKey is not { } key) return view.Pose;
        HeldMotion motion = held.Motion.Motions[held.Look(view.Look)!.Motion];
        return motion.Track(key.Action.Id) is { } track && key.Key < track.Length ? motion.Poses.GetValueOrDefault(track[key.Key].Pose) : null;
    }

    // Where a look's drawn model is in a pose (camera space): the look placed by the pose, its fit inside look space after.
    private (Vector3 At, Quaternion Turn) Drawn(HeldLookDefinition look, HeldPose pose, bool offHand)
    {
        (Vector3 at, Quaternion turn) = look.Place(pose, offHand);
        Transform fit = Fit(look);
        return (at + Vector3.Transform(fit.Translation, turn), Quaternion.Normalize(turn * fit.Rotation));
    }

    // Where a look's drawn model is when its main grip is held at a point and turn (camera space), as a hand holds it.
    private (Vector3 At, Quaternion Turn) Held(HeldLookDefinition look, (Vector3 Grip, Quaternion Look) hold)
    {
        Transform fit = Fit(look);
        return (hold.Grip - Vector3.Transform(look.Grips.Main - fit.Translation, hold.Look), Quaternion.Normalize(hold.Look * fit.Rotation));
    }

    // Starts developer preview punches (riders.dev.held.feel) on weapon-led looks.
    private void Punch()
    {
        foreach (var (hand, kind) in felt)
        {
            if (hands[hand].Look == "") continue;
            HeldPunch punch = held.Feedback.Punch(kind);
            hands[hand].Layers.Start(hands[hand].Object, punch, Now(hand).Turn, hand == OffHand,
                viewing is null ? TweenClock.World : TweenClock.Realtime);
        }
        felt.Clear();
    }

    // How a look is drawn inside look space: its converted model centred on its bounds, scaled so its longest side is
    // the authored length and turned by the authored rotation (read each time, so tuning them shows at once), or its box.
    private Transform Fit(HeldLookDefinition look)
    {
        if (looks[look.Id].Mesh is not { } mesh || look.Model is not { } model)
            return new Transform(Vector3.Zero, Quaternion.Identity, look.Box.Size);
        Vector3 extent = mesh.BoundsMax - mesh.BoundsMin, centre = (mesh.BoundsMax + mesh.BoundsMin) / 2;
        float scale = model.Length / MathF.Max(1e-4f, MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z)));
        Quaternion rotation = HeldFrames.Turn(model.Rotation);
        return new Transform(Vector3.Transform(-centre * scale, rotation), rotation, new Vector3(scale));
    }

    private Appearance Box(HeldBox box)
    {
        Appearance made = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, Authored.Color(box.Color)));
        boxes.Add(made);
        return made;
    }
}
