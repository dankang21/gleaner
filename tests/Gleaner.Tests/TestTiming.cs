using System.Globalization;

namespace Gleaner.Tests;

/// <summary>
/// Wall-clock limits of the tests that guard against slow code (quadratic work, a blocked UI thread). The limits suit
/// an ordinary PC; the environment variable GLEANER_TEST_TIME_FACTOR (a positive number, for example 3 on a slow or busy
/// machine) multiplies all of them. Tests that assert such a limit carry the trait <c>Category=Performance</c>, so
/// <c>dotnet test --filter "Category!=Performance"</c> skips them.
/// </summary>
internal static class TestTiming
{
    /// <summary>The trait value of the tests that assert a wall-clock limit: <c>[Trait("Category", TestTiming.Category)]</c>.</summary>
    public const string Category = "Performance";

    /// <summary>GLEANER_TEST_TIME_FACTOR, read once; 1 when it is not set or not a positive number (invariant culture).</summary>
    public static double Factor { get; } = ReadFactor(Environment.GetEnvironmentVariable("GLEANER_TEST_TIME_FACTOR"));

    /// <summary>A limit of <paramref name="milliseconds"/> on an ordinary PC, multiplied by <see cref="Factor"/>.</summary>
    public static TimeSpan Limit(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds * Factor);

    /// <summary>A limit in whole milliseconds, multiplied by <see cref="Factor"/> (rounded up).</summary>
    public static int Ms(int milliseconds) => (int)Math.Min(int.MaxValue, Math.Ceiling(milliseconds * Factor));

    private static double ReadFactor(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double factor) && double.IsFinite(factor) && factor > 0
            ? factor
            : 1;
}
