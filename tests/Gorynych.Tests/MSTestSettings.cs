[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

internal static class TestProcessIsolation
{
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void Enable() => Environment.SetEnvironmentVariable("GORYNYCH_TEST_REQUIRE_ISOLATION", "1");
}