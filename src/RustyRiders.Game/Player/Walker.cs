using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.FirstPerson;
using Rusty.Engine.Input;
using RustyRiders.Game.Actors;
using RustyRiders.Game.Held;
using RustyRiders.Game.Input;
using RustyWorlds.Actors;
using RustyWorlds.Between;
using RustyWorlds.Flying;
using RustyWorlds.Holding;
using RustyWorlds.Moving;
using RustyWorlds.Places;
using RustyWorlds.Playing;
using RustyWorlds.Pressing;
using RustyWorlds.Walking;

namespace RustyRiders.Game.Player;

/// <summary>
/// First-person player body and camera: <see cref="OnFoot"/> prepares speeds, stance and deliberate travel around Engine
/// character steps, <see cref="BodyMotion"/> turns resolved <see cref="MoveStep"/> travel, landings and combat blows into
/// camera-local <see cref="ViewOffset"/> and per-hand offsets, <see cref="FirstPersonView"/> separates authoritative
/// <see cref="Gaze"/> from visual motion (respecting <see cref="FpsInput.CameraMotion"/>) and discontinuity cuts,
/// <see cref="StickControl"/> manages focus and post-deadzone stick latches over <see cref="FpsInput"/>,
/// <see cref="FlyingView"/> owns free flight, and <see cref="BodyRecovery"/> frees unresolved penetration safely.
/// </summary>
internal sealed class Walker : IDisposable
{
    private const string ScenePlace = "scene";
    private const float FloorProbeDepth = 10_000f;

    private readonly IEngineContext engine;
    private readonly WalkerTuning tuning;
    private readonly CharacterControllerConfig baseline;
    private readonly WalkerMoveRules moveRules;
    private readonly OnFoot onFoot;
    private readonly FirstPersonView view;
    private readonly StickControl stick;
    private readonly FlyingView flying;
    private readonly BodyRecovery recovery;
    private readonly Camera camera;
    private readonly Dictionary<string, BodyMotion> motionFamilies = new(StringComparer.Ordinal);
    private BodyMotion defaultMotion;
    private BodyMotion bodyMotion;
    private MotionAmounts lastSyncedAmounts = MotionAmounts.None;
    private string activeMotionId = "";
    private IWalkScene scene;
    private LevelRoster? actors;
    private Barriers barriers;
    private WalkGround ground;
    private ulong commandSequence;
    private bool jumpPending;

    internal Walker(IEngineContext engine, WalkerTuning tuning, BodyMotionDefinition motion, IWalkScene scene)
    {
        this.engine = engine;
        this.tuning = tuning;
        this.scene = scene;
        defaultMotion = motion.Create();
        bodyMotion = defaultMotion;
        lastSyncedAmounts = defaultMotion.Amounts;
        motionFamilies[""] = defaultMotion;

        CharacterControllerConfig standard = engine.Spatial.DefaultCharacterControllerConfig();
        baseline = standard with
        {
            Shape = standard.Shape with { StandingHeight = tuning.Height, CrouchedHeight = tuning.CrouchedHeight, Radius = tuning.Radius },
            Ground = standard.Ground with { ForwardSpeed = tuning.Speed, BackwardSpeed = tuning.Speed, StrafeSpeed = tuning.Speed },
            Air = standard.Air with { MaximumSpeed = tuning.Speed, WishSpeedCap = tuning.Speed },
            Vertical = standard.Vertical with { Gravity = tuning.Gravity, JumpSpeed = tuning.JumpSpeed },
            Surface = standard.Surface with
            {
                MaximumStepHeight = tuning.MaximumStepHeight,
                MaximumSlopeRadians = tuning.MaximumSlopeDegrees * MathF.PI / 180f,
            },
        };
        engine.Spatial.ValidateCharacterControllerConfig(baseline);

        MoveTuning moveTuning = tuning.ToMoveTuning();
        moveRules = new WalkerMoveRules(moveTuning);
        onFoot = new OnFoot(moveTuning, moveRules);
        view = new FirstPersonView(tuning.ToViewTuning());
        stick = new StickControl(tuning.ToStickTuning());
        barriers = new Barriers(engine.Spatial, scene.Session);
        ground = new WalkGround(barriers);
        flying = new FlyingView(new FlownOver(this), tuning.ToFlyingTuning());
        flying.Choose(tuning.FlySpeed);
        recovery = new BodyRecovery(new RecoveryRules
        {
            Places = null,
            StepUp = tuning.MaximumStepHeight,
            SteepestSlopeRadians = tuning.MaximumSlopeDegrees * MathF.PI / 180f,
        });

        Input = new FpsInput(engine, FpsInputConfig.Standard with
        {
            Bindings = FpsInputBindings.Standard with
            {
                UseKey = KeyboardControl.None,
                UseButton = ControllerButton.None,
            },
            PointerLookConfig = FpsInputConfig.Standard.PointerLookConfig with
            {
                HorizontalRadiansPerUnit = tuning.PointerRadiansPerUnit,
                VerticalRadiansPerUnit = tuning.PointerRadiansPerUnit,
            },
            FieldOfViewDegrees = tuning.FieldOfViewDegrees,
            MovesCamera = true,
            CrouchSwitching = PlayerActionSwitching.Hold,
            SprintSwitching = PlayerActionSwitching.Hold,
            Sets = [RidersControls.PlaySet],
        }, RidersControls.All);

        Reset();
        camera = engine.CameraView.CreateCamera(view.Describe(EyePosition, Input));
        engine.CameraView.SetActiveCamera(camera);
    }

    internal FpsInput Input { get; }
    internal OnFoot OnFoot => onFoot;
    internal BodyMotion BodyMotion => bodyMotion;
    internal FirstPersonView View => view;
    internal StickControl Stick => stick;
    internal ControlFocus Focus => stick.Focus;
    internal FlyingView FlyingView => flying;
    internal BodyRecovery Recovery => recovery;
    internal MoveStep LastStep { get; private set; }
    internal RecoveryReport? LastRecovery { get; private set; }
    internal Barriers Barriers => barriers;
    internal WalkGround Ground => ground;
    internal float MaxSlopeRadians => tuning.MaximumSlopeDegrees * MathF.PI / 180f;
    internal float? GroundUnder(Vector3 eyes) => ground.FloorUnder(eyes, 0f, FloorProbeDepth);

    /// <summary>Free flight via <see cref="FlyingView"/>: converted meshes do not collide, so walking cannot climb them.</summary>
    internal bool Flying => flying.IsUp;
    /// <summary>The authored walking and sprinting speeds (m/s).</summary>
    internal (float Walk, float Sprint) Speeds => (tuning.Speed, tuning.SprintSpeed);
    internal LookState LookState => view.Look;
    /// <summary>Walking off the ground: in a jump or a fall.</summary>
    internal bool Airborne => !Flying && !Motion.Grounded;
    /// <summary>Whether a jump was requested through the shared action vocabulary and awaits the next step.</summary>
    internal bool JumpPending => jumpPending;
    internal Vector3 Position { get; private set; }
    internal CharacterMotion Motion { get; private set; }
    internal float Height => Motion.Stance == CharacterStance.Crouched ? tuning.CrouchedHeight : tuning.Height;
    internal BodySize BodySize => new(tuning.Radius, Height);
    internal Vector3 Feet => Position - Vector3.UnitY * (Height / 2f);
    /// <summary>Observer world position for scene descriptions (flying eyes while in free flight, body position on foot).</summary>
    internal Vector3 ViewPosition => Flying ? flying.Eyes : Position;
    /// <summary>Observer coordinates for HUD display (flying eyes while in free flight, body feet on foot).</summary>
    internal Vector3 DisplayLocation => Flying ? flying.Eyes : Feet;
    /// <summary>The steady authoritative eye actions aim from: purely visual head bob never alters it.</summary>
    internal Vector3 EyePosition => view.EyesFromCentre(Position, BodySize, Motion.Stance);
    /// <summary>Where the walker looks, as a unit vector (pitch included): the authoritative aim of its actions.</summary>
    internal Vector3 Forward => view.Forward;
    /// <summary>Authoritative gaze ray (steady eye + forward), unaffected by purely visual eye motion.</summary>
    internal Gaze Gaze => view.GazeAt(EyePosition);
    /// <summary>The purely visual view offset applied to <see cref="FirstPersonView"/> (zero while flying or when <see cref="FpsInput.CameraMotion"/> is 0).</summary>
    internal ViewOffset EffectiveViewOffset =>
        Flying || Input.CameraMotion <= 0f ? ViewOffset.None : bodyMotion.ViewOffset;
    /// <summary>The camera's head bob now (developer readout), respecting <see cref="FpsInput.CameraMotion"/>.</summary>
    internal (float Side, float Up, float RollDegrees) Bob
    {
        get
        {
            if (Flying || Input.CameraMotion <= 0f) return (0f, 0f, 0f);
            ViewOffset offset = bodyMotion.ViewOffset;
            float scale = Input.CameraMotion;
            return (offset.LocalPosition.X * scale, offset.LocalPosition.Y * scale, offset.RollDegrees * scale);
        }
    }

    /// <summary>Rebinds <see cref="BodyMotion"/> families to share the live-reloaded <see cref="BodyMotionDefinition"/> and authored motion loops owned by <see cref="HeldCatalog"/>.</summary>
    internal void BindBodyMotion(BodyMotionDefinition definition, HeldMotionCatalog? motions = null)
    {
        motionFamilies.Clear();
        defaultMotion = definition.Create();
        lastSyncedAmounts = defaultMotion.Amounts;
        motionFamilies[""] = defaultMotion;
        if (motions is not null)
        {
            foreach ((string id, HeldMotion heldMotion) in motions.Motions)
                if (heldMotion.Loops is { } loops)
                    motionFamilies[id] = definition.Create(loops);
        }
        bodyMotion = motionFamilies.GetValueOrDefault(activeMotionId, defaultMotion);
    }

    /// <summary>Switches the active <see cref="BodyMotion"/> to the shown look's motion family (preserving shared gait phase across all families).</summary>
    internal void SelectMotionFamily(string? motionId)
    {
        SyncMotionAmounts();
        activeMotionId = motionId ?? "";
        bodyMotion = motionFamilies.GetValueOrDefault(activeMotionId, defaultMotion);
    }

    /// <summary>Applies live-reloaded <see cref="BodyMotionDefinition"/> amounts and any structurally replaced <see cref="HeldLoops"/> in place.</summary>
    internal void RefreshBodyMotion(BodyMotionDefinition definition, HeldMotionCatalog? motions = null)
    {
        MotionAmounts amounts = definition.ToMotionAmounts();
        lastSyncedAmounts = amounts;
        foreach (BodyMotion family in motionFamilies.Values)
            family.Amounts = amounts;

        if (motions is null) return;
        float sharedGait = bodyMotion.GaitDistance;
        foreach ((string id, HeldMotion heldMotion) in motions.Motions)
        {
            if (heldMotion.Loops is not { } loops)
            {
                motionFamilies.Remove(id);
                continue;
            }
            if (motionFamilies.TryGetValue(id, out BodyMotion? existing)
                && ReferenceEquals(existing.Tuning.WalkLoops.Walk, loops.Walk)
                && ReferenceEquals(existing.Tuning.WalkLoops.Sprint, loops.Sprint)
                && ReferenceEquals(existing.Tuning.IdleLoops.Idle, loops.Idle))
            {
                continue;
            }
            BodyMotion rebuilt = definition.Create(loops);
            rebuilt.Amounts = amounts;
            SyncGaitDistance(rebuilt, sharedGait);
            motionFamilies[id] = rebuilt;
        }
        bodyMotion = motionFamilies.GetValueOrDefault(activeMotionId, defaultMotion);
    }

    /// <summary>Triggers a resolved combat <see cref="BlowCue"/> across all lockstepped motion families.</summary>
    internal void TriggerMotion(in BlowCue cue)
    {
        SyncMotionAmounts();
        foreach (BodyMotion family in motionFamilies.Values)
            family.Trigger(in cue);
    }

    /// <summary>Cuts gait, landing dip and blow springs cleanly across all motion families on discontinuities.</summary>
    internal void CutMotion()
    {
        foreach (BodyMotion family in motionFamilies.Values)
            family.Cut();
    }

    /// <summary>Updates <see cref="StickControl"/> focus ownership and live control sets.</summary>
    internal void SetFocus(ControlFocus focus, Presses? presses = null, string? ownerName = null)
    {
        stick.SetFocus(focus, Input, presses, ownerName);
        Input.Controls.Live(focus switch
        {
            ControlFocus.World or ControlFocus.ExternalView => RidersControls.PlaySet,
            ControlFocus.Screen => RidersControls.ScreenSet,
            _ => null,
        });

        if (focus != ControlFocus.World)
        {
            jumpPending = false;
            onFoot.ReleaseInput();
        }
    }

    /// <summary>Queues a jump for the next admitted character step.</summary>
    internal void Jump() => jumpPending = true;

    /// <summary>Clears any queued jump (on focus loss, flight, build hold or scene switch).</summary>
    internal void ClearJump() => jumpPending = false;

    /// <summary>Sets crouch intent through <see cref="OnFoot"/>.</summary>
    internal void Crouch(bool down, bool fromHold = false) => onFoot.Crouch(down, fromHold);

    /// <summary>Toggles crouch intent through <see cref="OnFoot"/>.</summary>
    internal void ToggleCrouch() => onFoot.ToggleCrouch();

    /// <summary>Sets sprint intent through <see cref="OnFoot"/>.</summary>
    internal void Sprint(bool on) => onFoot.Sprint(on);

    /// <summary>Toggles sprint intent through <see cref="OnFoot"/>.</summary>
    internal void ToggleSprint() => onFoot.ToggleSprint();

    /// <summary>Begins one host update so split event slices consume stick elapsed time at most once.</summary>
    internal void BeginInput(float hostSeconds) => stick.BeginUpdate(hostSeconds);

    /// <summary>
    /// Consumes an update's events through <see cref="StickControl"/> on host time, turning <see cref="FirstPersonView"/>
    /// or steering <see cref="FlyingView"/> according to <see cref="Focus"/>. Jump, crouch and sprint edges are routed
    /// through <see cref="RidersActions"/>.
    /// </summary>
    /// <param name="hostSeconds">Unscaled host seconds since the last update, so look keeps its speed while gameplay time holds or slows.</param>
    /// <param name="worldHeld">Whether the world is currently held/waiting.</param>
    internal StickFrame ReadInput(ReadOnlySpan<ProductInputEvent> events, float hostSeconds, bool worldHeld = false)
    {
        BeginInput(hostSeconds);
        return ReadInputSlice(events, consumeInterval: true, worldHeld);
    }

    /// <summary>Consumes one event slice within an update started by <see cref="BeginInput"/>.</summary>
    internal StickFrame ReadInputSlice(ReadOnlySpan<ProductInputEvent> events, bool consumeInterval, bool worldHeld = false)
    {
        bool fineAim = Input.Controls.Held(RidersControls.FineAim);
        StickFrame frame = stick.Consume(Input, events, consumeInterval, fineAim: fineAim, worldHeld: worldHeld);
        if (frame.Focus == ControlFocus.ExternalView)
        {
            flying.Choose(frame.ExternalFrame.SprintHeld ? tuning.FlySprintSpeed : tuning.FlySpeed);
            flying.Fly(Input, frame.ExternalFrame, frame.IntervalConsumed);
            return frame;
        }
        if (frame.Focus == ControlFocus.World)
        {
            view.ApplyLook(Input, in frame, frame.IntervalConsumed, moving: frame.WorldMovement != Vector2.Zero);
            SyncActors();
        }
        return frame;
    }

    /// <summary>Toggles free flight on or off via <see cref="FlyingView"/> with an explicit camera cut.</summary>
    internal void ToggleFlight()
    {
        if (flying.IsUp)
            flying.Return();
        else
            flying.Lift();
        jumpPending = false;
        onFoot.ReleaseInput();
        CutMotion();
        view.Cut();
    }

    /// <summary>Sets the walker down on solid ground beneath <see cref="FlyingView"/> when room and slope permit.</summary>
    internal bool SetDownFromFlight() => flying.SetDown();

    /// <param name="movementScale">How much of the movement speed moves the body (0 while stunned, else pace).</param>
    /// <param name="externalVelocity">A velocity driving the body regardless of input (a knockback effect).</param>
    /// <param name="push">Metres pushed this step by a blow or blast (<see cref="Doing.Goes"/>).</param>
    /// <param name="calm">Plain gameplay action facts calming gait and breath in <see cref="BodyMotion"/>.</param>
    /// <param name="groundRevision">Optional caller revision bumped when scene collision changes while held.</param>
    internal void Step(FpsInputFrame input, bool jumpPressed, float delta, float movementScale, Vector3 externalVelocity,
        Vector3 push = default, ActionCalm calm = default, ulong groundRevision = 0)
    {
        if (Flying) return;

        bool canMove = float.IsFinite(movementScale) && movementScale > 0f;
        moveRules.MovementScale = canMove ? movementScale : 0f;
        Vector2 wish = canMove ? input.Movement : Vector2.Zero;
        Vector3 shove = externalVelocity * delta + push;
        bool shouldJump = (jumpPressed || jumpPending) && canMove;
        jumpPending = false;

        CharacterMotion before = Motion;
        MovePlan plan = onFoot.Prepare(baseline, before, wish, SurfaceGrip.Normal, delta, shove: shove);
        CharacterStepReceipt receipt;
        try
        {
            receipt = engine.Spatial.ProposeCharacterStep(new CharacterStepRequest(
                scene.Session,
                Position,
                before,
                default,
                ReadOnlyMemory<CharacterObstacle>.Empty,
                ReadOnlyMemory<CharacterMeshInstance>.Empty,
                plan.Config,
                new CharacterControllerCommand(
                    default,
                    plan.Wish,
                    view.Look.YawRadians,
                    shouldJump,
                    input.JumpHeld,
                    plan.CrouchRequested,
                    plan.ExternalVelocity,
                    plan.ExternalImpulse,
                    delta,
                    ++commandSequence)));
        }
        catch (EngineCallException failure) when (BodyRecovery.IsUnresolvedPenetration(failure))
        {
            Spot current = new(ScenePlace, Feet, view.Look.YawRadians);
            RecoveryResult result = recovery.Recover(
                ground,
                current,
                before,
                BodySize,
                baseline.Shape.ContactSkin,
                SpotToScene,
                SceneToSpot,
                ReadOnlyMemory<CharacterObstacle>.Empty,
                collidersPending: false,
                failure,
                delta,
                groundRevision);
            LastRecovery = result.Report;
            if (result.Moved && result.Spot is Spot recovered)
            {
                Motion = result.Motion;
                Position = recovered.Feet + Vector3.UnitY * (Height / 2f + baseline.Shape.ContactSkin);
                CutMotion();
                view.Cut();
                SyncActors();
            }
            return;
        }

        LastRecovery = null;
        MoveStep step = onFoot.Settle(plan, before, receipt, delta);
        LastStep = step;
        Position = receipt.Transform.Translation;
        Motion = step.Motion;
        view.Advance(delta);
        ActionCalm effectiveCalm = calm with { Crouched = calm.Crouched || step.Stance == CharacterStance.Crouched };
        SyncMotionAmounts();
        foreach (BodyMotion family in motionFamilies.Values)
            family.Step(in step, tuning.Speed, tuning.SprintSpeed, delta, in effectiveCalm);

        recovery.NoteHealthy(new Spot(ScenePlace, Feet, view.Look.YawRadians), BodySize, Motion.Stance, Motion.Grounded);
        SyncActors();
    }

    /// <summary>Binds the active scene's <see cref="LevelRoster"/> so player transforms stay synced and <see cref="Barriers"/> is shared.</summary>
    internal void BindActors(LevelRoster? levelActors)
    {
        actors = levelActors;
        if (levelActors is not null && ReferenceEquals(levelActors.Session, scene.Session))
        {
            barriers = levelActors.Barriers;
            ground = new WalkGround(barriers);
            SyncActors();
        }
    }

    /// <summary>Moves the walker into another scene's collision, at that scene's spawn, clearing recovery history.</summary>
    internal void Enter(IWalkScene next, Barriers? sharedBarriers = null)
    {
        scene = next;
        if (actors is not null && !ReferenceEquals(actors.Session, next.Session))
            actors = null;
        barriers = sharedBarriers ?? new Barriers(engine.Spatial, scene.Session);
        ground = new WalkGround(barriers);
        Reset();
    }

    /// <summary>Stands the walker at <paramref name="feet"/> facing a yaw, and a pitch if given (developer overrides / tests).</summary>
    internal void Place(Vector3 feet, float yawDegrees, float pitchDegrees = 0, bool onFloor = false, bool crouched = false)
    {
        flying.Return();
        CharacterStance stance = crouched ? CharacterStance.Crouched : CharacterStance.Standing;
        float height = stance == CharacterStance.Crouched ? tuning.CrouchedHeight : tuning.Height;
        Position = feet + Vector3.UnitY * (height / 2f + baseline.Shape.ContactSkin);
        Motion = onFloor
            ? new CharacterMotion(Vector3.Zero, Vector3.Zero, true, stance, 0f, 0f, 0f, false, 0,
                Vector3.Zero, Vector3.Zero, Quaternion.Identity, Vector3.Zero, Position.Y, Position.Y, 0, 0)
            : default(CharacterMotion) with { Stance = stance };
        onFoot.Place(stance);
        jumpPending = false;
        view.Place(new LookState(yawDegrees * MathF.PI / 180f, pitchDegrees * MathF.PI / 180f));
        recovery.Invalidate();
        LastRecovery = null;
        LastStep = default;
        Stood();
        SyncActors();
    }

    /// <summary>The walker yaw that faces from one point to another (positive yaw turns right; 0 faces -Z).</summary>
    internal static float YawDegreesToward(Vector3 from, Vector3 to) => MathF.Atan2(to.X - from.X, -(to.Z - from.Z)) * 180f / MathF.PI;

    internal void Reset()
    {
        flying.Return();
        Position = scene.SpawnFeet + Vector3.UnitY * (tuning.Height / 2f + baseline.Shape.ContactSkin);
        Motion = default;
        onFoot.Place(CharacterStance.Standing);
        jumpPending = false;
        view.Place(new LookState(scene.SpawnYawDegrees * MathF.PI / 180f, 0f));
        recovery.Invalidate();
        LastRecovery = null;
        LastStep = default;
        stick.Reset(Input);
        Input.Controls.DropAll();
        Stood();
        SyncActors();
    }

    /// <summary>Releases held movement/stance inputs cleanly without moving the body.</summary>
    internal void ReleaseInput()
    {
        jumpPending = false;
        Input.Physical.Clear();
        Input.Controls.DropAll();
        onFoot.ReleaseInput();
    }

    internal void Publish(double sampleTime, bool worldHeld = false)
    {
        ViewOffset visualOffset = Flying ? ViewOffset.None : bodyMotion.ViewOffset;
        CameraSampleRequest sample = view.Sample(
            camera,
            EyePosition,
            Input,
            sampleTime,
            flying,
            visualOffset,
            new ViewClearance(barriers),
            worldHeld);
        engine.CameraView.UpdateCameraSample(sample);
    }

    public void Dispose()
    {
        engine.CameraView.ClearActiveCamera(new ClearActiveCameraRequest(0));
        camera.Dispose();
        Input.Dispose();
    }

    // A placement, not a move: gait, landing dip and blow impulses cut cleanly to rest (cut is emitted by FirstPersonView).
    private void Stood() => CutMotion();

    private void SyncMotionAmounts()
    {
        MotionAmounts desired = bodyMotion.Amounts;
        if (desired == lastSyncedAmounts)
        {
            foreach (BodyMotion family in motionFamilies.Values)
            {
                if (family.Amounts != lastSyncedAmounts)
                {
                    desired = family.Amounts;
                    break;
                }
            }
        }
        if (desired == lastSyncedAmounts) return;
        lastSyncedAmounts = desired;
        foreach (BodyMotion family in motionFamilies.Values)
            family.Amounts = desired;
    }

    private void SyncGaitDistance(BodyMotion target, float gaitDistance)
    {
        if (gaitDistance <= 0f) return;
        float maxStride = MathF.Max(0.25f, target.Tuning.HeldSway.LongestStride * 0.9f);
        float remaining = gaitDistance;
        while (remaining > 1e-5f)
        {
            float chunk = MathF.Min(remaining, maxStride);
            float dt = chunk / MathF.Max(0.1f, tuning.Speed);
            MoveStep synthetic = new()
            {
                Grounded = true,
                Travelled = chunk,
                Speed = tuning.Speed,
                Stance = CharacterStance.Standing,
            };
            target.Step(in synthetic, tuning.Speed, tuning.SprintSpeed, dt);
            remaining -= chunk;
        }
    }

    private void SyncActors() => actors?.SyncPlayer(Feet, view.Look.YawRadians, BodySize);

    private static Vector3 SpotToScene(Spot spot) => spot.Feet;
    private static Spot SceneToSpot(Vector3 feet) => new(ScenePlace, feet, 0f);

    private sealed class WalkerMoveRules(MoveTuning tuning) : IMoveRules
    {
        internal float MovementScale { get; set; } = 1f;

        public MoveSpeeds Speeds(in MoveContext context)
        {
            float scale = float.IsFinite(MovementScale) && MovementScale > 0f ? MovementScale : 0f;
            MoveSpeeds baseSpeeds = tuning.DefaultSpeeds(context);
            return scale > 0f
                ? (baseSpeeds with { AirMaximum = baseSpeeds.Forward }).Scaled(scale)
                : MoveSpeeds.Uniform(0f);
        }
    }

    private sealed class FlownOver(Walker walker) : IFlownOver
    {
        public (Vector3 Eyes, LookState Look) Player => (walker.EyePosition, walker.LookState);

        public float? GroundUnder(Vector3 eyes) => walker.ground.FloorUnder(eyes, 0f, FloorProbeDepth);

        public float Clear(Vector3 from, Vector3 to) => walker.barriers.Clear(Reaching.Look, from, to);

        public string? SetDown(Vector3 eyes, LookState look)
        {
            float steepest = walker.tuning.MaximumSlopeDegrees * MathF.PI / 180f;
            Landing landing = Landing.Under(walker.ground, walker.BodySize, eyes, FloorProbeDepth, steepest);
            if (landing.Stop != LandingStop.None)
            {
                return landing.Stop switch
                {
                    LandingStop.TooSteep => "It is too steep to stand under you.",
                    LandingStop.NoRoom => "There is no room to stand under you.",
                    LandingStop.TooDeep => "The water under you is too deep to stand in.",
                    _ => "There is no ground under you.",
                };
            }
            walker.Place(
                landing.Feet,
                float.RadiansToDegrees(look.YawRadians),
                float.RadiansToDegrees(look.PitchRadians),
                onFloor: true,
                crouched: walker.Motion.Stance == CharacterStance.Crouched);
            return null;
        }
    }
}
