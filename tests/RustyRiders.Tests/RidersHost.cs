using System.Text;
using Rusty.Engine;
using Rusty.Engine.Input;
using Rusty.Engine.Testing;
using RustyRiders.Game;

namespace RustyRiders.Tests;

/// <summary>
/// Headless test host over the real Engine using the repository's checked-in <c>content/</c> tree
/// (excluding ignored <c>content/art/</c>, so tests run identically locally and in CI with no art sync or GPU).
/// </summary>
internal static class RidersHost
{
    internal const double FixedDelta = 1d / 60d;

    private static readonly string RepoRoot =
        Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));

    private static readonly Lazy<Dictionary<string, ReadOnlyMemory<byte>>> CheckedInContent = new(() =>
    {
        string contentRoot = Path.Combine(RepoRoot, "content");
        string artPrefix = "art" + Path.DirectorySeparatorChar;
        Dictionary<string, ReadOnlyMemory<byte>> files = new(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(contentRoot, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(contentRoot, file);
            if (relative.StartsWith(artPrefix, StringComparison.OrdinalIgnoreCase)
                || string.Equals(relative, "art", StringComparison.OrdinalIgnoreCase))
                continue;
            files[relative.Replace('\\', '/')] = File.ReadAllBytes(file);
        }
        return files;
    });

    /// <summary>Creates a headless Engine host backed by an explicit or auto-cleaned temporary persistence root.</summary>
    internal static Session Create(string? persistenceRoot = null, IReadOnlyDictionary<string, string>? contentOverrides = null)
    {
        bool owned = persistenceRoot is null;
        string root = persistenceRoot ?? Path.Combine(Path.GetTempPath(), $"rusty-riders-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        IReadOnlyDictionary<string, ReadOnlyMemory<byte>> content = CheckedInContent.Value;
        if (contentOverrides is { Count: > 0 })
        {
            Dictionary<string, ReadOnlyMemory<byte>> merged = new(CheckedInContent.Value, StringComparer.Ordinal);
            foreach ((string key, string value) in contentOverrides)
                merged[key] = Encoding.UTF8.GetBytes(value);
            content = merged;
        }
        EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = content,
            PersistenceRoot = root,
        });
        return new Session(host, root, owned);
    }

    internal static string ReadCheckedInContent(string relativePath) =>
        Encoding.UTF8.GetString(CheckedInContent.Value[relativePath].Span);

    internal sealed class Session(EngineTestHost host, string persistenceRoot, bool owned) : IDisposable
    {
        internal EngineTestHost Host => host;
        internal void Call(Action<IEngineContext> action) => host.Call(action);
        internal T Call<T>(Func<IEngineContext, T> action) => host.Call(action);

        public void Dispose()
        {
            host.Dispose();
            if (owned && Directory.Exists(persistenceRoot))
                Directory.Delete(persistenceRoot, recursive: true);
        }
    }

    internal static ProductInputEvent MenuIntent(string action) => new()
    {
        Kind = InputEventKind.DirectProductPayload,
        ValueKind = InputValueKind.ProductPayload,
        Intent = Encoding.UTF8.GetBytes("riders.menu"),
        PayloadContract = Encoding.UTF8.GetBytes("riders.menu.v1"),
        PayloadData = Encoding.UTF8.GetBytes($"{{\"action\":\"{action}\"}}"),
    };

    internal static ProductInputEvent PackIntent(string jsonPayload) => new()
    {
        Kind = InputEventKind.DirectProductPayload,
        ValueKind = InputValueKind.ProductPayload,
        Intent = Encoding.UTF8.GetBytes("worlds.pack"),
        PayloadContract = Encoding.UTF8.GetBytes("worlds.pack.v1"),
        PayloadData = Encoding.UTF8.GetBytes(jsonPayload),
    };

    internal static ProductInputEvent HotbarIntent(string jsonPayload) => new()
    {
        Kind = InputEventKind.DirectProductPayload,
        ValueKind = InputValueKind.ProductPayload,
        Intent = Encoding.UTF8.GetBytes("worlds.hotbar"),
        PayloadContract = Encoding.UTF8.GetBytes("worlds.hotbar.v1"),
        PayloadData = Encoding.UTF8.GetBytes(jsonPayload),
    };

    internal static ProductInputEvent LoadingIntent(string jsonPayload) => new()
    {
        Kind = InputEventKind.DirectProductPayload,
        ValueKind = InputValueKind.ProductPayload,
        Intent = Encoding.UTF8.GetBytes("worlds.loading"),
        PayloadContract = Encoding.UTF8.GetBytes("worlds.loading.v1"),
        PayloadData = Encoding.UTF8.GetBytes(jsonPayload),
    };

    internal static ProductInputEvent KeyDown(KeyboardControl control) => new()
    {
        Kind = InputEventKind.Key,
        Keyboard = control,
        Edge = InputEdge.Pressed,
    };

    internal static ProductInputEvent KeyUp(KeyboardControl control) => new()
    {
        Kind = InputEventKind.Key,
        Keyboard = control,
        Edge = InputEdge.Released,
    };

    internal static ProductInputEvent PointerDown(PointerButton button) => new()
    {
        Kind = InputEventKind.PointerButton,
        PointerButton = button,
        Edge = InputEdge.Pressed,
    };

    internal static ProductInputEvent PointerUp(PointerButton button) => new()
    {
        Kind = InputEventKind.PointerButton,
        PointerButton = button,
        Edge = InputEdge.Released,
    };

    internal static ProductInputEvent PointerDelta(float dx, float dy) => new()
    {
        Kind = InputEventKind.PointerDelta,
        X = dx,
        Y = dy,
    };

    internal static ProductInputEvent Wheel(WheelDirection direction) => new()
    {
        Kind = InputEventKind.Wheel,
        Edge = InputEdge.Pressed,
        Y = direction == WheelDirection.Up ? -100f : 100f,
    };

    internal static ProductInputEvent ControllerButtonDown(ControllerButton button) => new()
    {
        Kind = InputEventKind.ControllerButton,
        ControllerButton = button,
        Edge = InputEdge.Pressed,
    };

    internal static ProductInputEvent ControllerButtonUp(ControllerButton button) => new()
    {
        Kind = InputEventKind.ControllerButton,
        ControllerButton = button,
        Edge = InputEdge.Released,
    };

    internal static ProductInputEvent ControllerAxis(ControllerAxis axis, float value) => new()
    {
        Kind = InputEventKind.ControllerAxis,
        ControllerAxis = axis,
        X = value,
    };

    internal static ProductInputEvent Clear(InputClearReason reason = InputClearReason.FocusLoss) => new()
    {
        Kind = InputEventKind.Clear,
        ClearReason = reason,
    };

    /// <summary>Drives <see cref="RustyRidersProduct.Update"/> with simulated gameplay-time step admission.</summary>
    internal sealed class Driver
    {
        private readonly IEngineContext engine;
        private readonly RustyRidersProduct product;
        private ulong simulationStep;

        internal Driver(IEngineContext engine, RustyRidersProduct product)
        {
            this.engine = engine;
            this.product = product;
            product.Start();
        }

        internal double GameplayRate => engine.GameplayTime.Read().Rate;

        /// <summary>Leaves the main menu into active level play.</summary>
        internal void EnterPlay()
        {
            Tick(0, MenuIntent("play"));
            Tick(0);
        }

        /// <summary>Enters play and settles initial spawn onto the floor so the waiting world holds cleanly.</summary>
        internal void EnterPlayAndSettle()
        {
            EnterPlay();
            for (int i = 0; i < 20 && product.Walker.Airborne; i++) Tick();
            Tick();
        }

        /// <summary>
        /// Runs one host frame (<see cref="FixedDelta"/>), admitting one step whenever the Engine's live gameplay rate is
        /// positive (or an explicit <paramref name="admittedSteps"/> override).
        /// </summary>
        internal void Tick(uint? admittedSteps = null, params ProductInputEvent[] input)
        {
            double rate = GameplayRate;
            uint steps = admittedSteps ?? (rate > 0d ? 1u : 0u);
            ProductUpdateFacts facts = new(
                ProductLifecycleState.Running,
                1,
                1,
                0,
                simulationStep,
                60,
                steps,
                0,
                FixedDelta,
                true,
                rate,
                0,
                FixedDelta);
            product.Update(new ProductUpdate(facts, input));
            simulationStep += steps;
        }
    }
}
