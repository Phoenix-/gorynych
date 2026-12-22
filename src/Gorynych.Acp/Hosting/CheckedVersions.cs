namespace Gorynych.Acp.Hosting;

/// <summary>Versions checked by the adapters and doctor; minimums are independent of checks.</summary>
public static class CheckedVersions
{
    public static readonly string[] Claude = ["2.1.332"];
    public static readonly string[] Codex = ["0.173.0"];
    public static readonly string[] Kimi = ["2.5.2", "2.8.1"];
    public static readonly string[] Dsh = ["0.2.2-rc.1", "0.2.2-rc.5"];
    public static readonly string[] Omp = ["19.3.0", "19.4.9", "19.6.1", "19.7.0"];
    public const string ClaudeAcp = "0.117.1";
    public const string CodexAcp = "2.15.0";
    public const string AdapterBundle = "e6d5ac17ee3ecee6";
    public const string BundledNode = "26.12.1";
    public const string BundledClaudeAcp = "0.119.2-gorynych.2";
    public const string BundledCodexAcp = "2.17.0-gorynych.1";
    public const string ClaudeMinimum = "2.1.328";
}
