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
    internal static Session Create(string? persistenceRoot = null)
    {
        bool owned = persistenceRoot is null;
        string root = persistenceRoot ?? Path.Combine(Path.GetTempPath(), $"rusty-riders-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions
        {
            Content = CheckedInContent.Value,
            PersistenceRoot = root,
        });
        return new Session(host, root, owned);
    }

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

    /// <summary>Drives <see cref="RustyRidersProduct.Update"/> with simulated gameplay-time step admission.</summary>
    internal sealed class Driver
    {
        private readonly IEngineContext engine;
        private readonly RustyRidersProduct product;
        private ulong simulationStep;
        private uint advanceRemaining;

        internal Driver(IEngineContext engine, RustyRidersProduct product)
        {
            this.engine = engine;
            this.product = product;
            product.Start();
        }

        internal double GameplayRate => engine.GameplayTime.Read().Rate;
        internal uint AdvanceRemainingSteps => advanceRemaining;

        /// <summary>Leaves the main menu into active level play.</summary>
        internal void EnterPlay()
        {
            Tick(0, MenuIntent("play"));
            Tick(0);
        }

        /// <summary>
        /// Runs one host frame (<see cref="FixedDelta"/>), admitting steps from the Engine's live gameplay-time state
        /// (or an explicit <paramref name="admittedSteps"/> override).
        /// </summary>
        internal void Tick(uint? admittedSteps = null, params ProductInputEvent[] input)
        {
            var time = engine.GameplayTime.Read();
            uint steps;
            if (admittedSteps.HasValue)
                steps = admittedSteps.Value;
            else if (advanceRemaining > 0 || time.Rate > 0)
                steps = 1;
            else
                steps = 0;

            uint beforeAdvance = advanceRemaining;
            if (beforeAdvance > 0 && steps > 0)
            {
                advanceRemaining = beforeAdvance > steps ? beforeAdvance - steps : 0;
                if (advanceRemaining == 0) engine.GameplayTime.SetRate(product.Time.Tuning.HeldRate);
                else engine.GameplayTime.Advance(advanceRemaining * FixedDelta);
            }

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
                beforeAdvance > 0 ? 1d : time.Rate,
                advanceRemaining,
                FixedDelta);
            product.Update(new ProductUpdate(facts, input));
            simulationStep += steps;

            var after = engine.GameplayTime.Read();
            if (after.AdvanceRemainingSteps > advanceRemaining)
                advanceRemaining = after.AdvanceRemainingSteps;
        }
    }
}
