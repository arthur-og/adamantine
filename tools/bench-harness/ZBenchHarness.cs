#nullable enable
using Terraria.ModLoader;

namespace ZBenchHarness;

/// <summary>
/// Standalone, zero-optimization benchmark microscope mod loaded LAST alphabetically.
/// Enables true "no-Adamantine" pure baseline runs AND untouched historical version testing
/// across all Adamantine releases without modifying a single line of historical code.
/// Completely inactive (zero hooks, zero overhead) unless ADAMANTINE_BENCH_HARNESS is set.
/// </summary>
public sealed class ZBenchHarness : Mod
{
}
