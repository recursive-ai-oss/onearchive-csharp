using System.Runtime.CompilerServices;

namespace RecursiveAI.OneCompress;

/// <summary>
/// The exceptions thrown by compression jobs on other threads. Writers drop errors from closing their output after a failed
/// write, but not these: a job that fails after the last write has no other place to say that the output is incomplete.
/// </summary>
internal static class JobFailures
{
    private static readonly ConditionalWeakTable<Exception, object> s_failures = [];

    public static void Add(Exception exception) => s_failures.AddOrUpdate(exception, s_failures);

    public static bool Contains(Exception exception) => s_failures.TryGetValue(exception, out _);
}
