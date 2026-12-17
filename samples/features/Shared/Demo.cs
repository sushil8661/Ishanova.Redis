namespace Ishanova.Redis.RedisCache.Samples;

/// <summary>
/// Console helpers of the feature samples: the Redis connection from the command line, step headings, and checked
/// expectations. Every sample ends with <see cref="Finish"/>, so its exit code tells whether it behaved as documented.
/// </summary>
internal static class Demo
{
    private static int s_checks;
    private static int s_failures;

    /// <summary>The first argument that is not an option, or a local Redis.</summary>
    public static string Connection(string[] args) =>
        args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal)) ?? "localhost:6379,abortConnect=false";

    /// <summary>A short random suffix, so repeated runs start with an empty cache.</summary>
    public static string RunId { get; } = Guid.NewGuid().ToString("N").Substring(0, 6);

    public static void Title(string title)
    {
        Console.WriteLine(title);
        Console.WriteLine(new string('=', title.Length));
    }

    public static void Step(string title)
    {
        Console.WriteLine();
        Console.WriteLine("-- " + title);
    }

    public static void Info(string text) => Console.WriteLine("   " + text);

    /// <summary>Prints the expectation and whether it held.</summary>
    public static void Check(bool condition, string expectation)
    {
        s_checks++;
        if (!condition)
        {
            s_failures++;
        }

        Console.WriteLine((condition ? "   [ok]   " : "   [FAIL] ") + expectation);
    }

    /// <summary>Prints the summary and returns the process exit code: 0 when every expectation held.</summary>
    public static int Finish()
    {
        Console.WriteLine();
        Console.WriteLine(s_failures == 0
            ? $"All {s_checks} checks passed."
            : $"{s_failures} of {s_checks} checks FAILED.");
        return s_failures == 0 ? 0 : 1;
    }
}
