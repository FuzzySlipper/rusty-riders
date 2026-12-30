using Xunit;

namespace RustyRiders.Tests;

/// <summary>
/// Tests that run one at a time after all parallelizable collections finish, because <see cref="RustyWorlds.Developing.Timings"/>
/// attaches the process-global <see cref="Rusty.Engine.EngineCalls.Listener"/> and zero-allocation measurements must not race with
/// background GC from concurrent tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ByThemselves
{
    public const string Name = "by themselves";
}
