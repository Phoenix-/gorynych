namespace Gorynych.Service;

/// <summary>A wrong command line or a request for help.</summary>
internal sealed class UsageException(string? problem, string? help = null) : Exception(problem ?? "usage")
{
    public string? Problem { get; } = problem;
    public string? Help { get; } = help;
}
