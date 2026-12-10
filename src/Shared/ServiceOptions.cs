using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Gorynych.Service;

internal enum HostsSetting { Default, On, Off }
internal enum ClaudeTransportSetting { Headless, Tui }
internal enum ClaudeChannelsSetting { Ask, Accept, Decline }

/// <summary>Off, on with the default port, or on with a specified port.</summary>
internal readonly record struct AhpSetting(int? Port)
{
    internal const int DefaultPort = 8766;

    internal static AhpSetting Parse(string? value) => new(value switch
    {
        null or "off" => null,
        "on" => DefaultPort,
        _ => (int)decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture),
    });
}

/// <summary>Effective service options and the explicit arguments that can be replayed by a starter.</summary>
internal sealed record ServiceOptions
{
    // The configuration source generator binds public setters.
    public string? Pipe { get; set; }
    public string? Data { get; set; }
    public bool Console { get; set; }
    public string? DefaultAgent { get; set; }
    public string[]? Agents { get; set; }
    public string? ClaudeModel { get; set; }
    public ClaudeTransportSetting? ClaudeTransport { get; set; }
    public ClaudeChannelsSetting? ClaudeChannels { get; set; }
    public string? OmpExecutable { get; set; }
    public string? ClaudeAcpExecutable { get; set; }
    public string? CodexAcpExecutable { get; set; }
    public HostsSetting Hosts { get; set; }
    public bool AcpV2 { get; set; }
    public bool NoChannel { get; set; }
    public bool NoPeers { get; set; }
    public bool PeerTurnReplies { get; set; } = true;
    public bool CompletionAuto { get; set; }
    public string? CompletionProject { get; set; }
    public string? CompletionGroup { get; set; }
    public string? CompletionInstance { get; set; }
    public string? CompletionObserveProject { get; set; }
    public string? CompletionObserveGroup { get; set; }
    public string? CompletionObserveInstance { get; set; }

    // Configuration stores scalar values as text. These properties retain the file's wire shapes
    // for the generated binder; callers use the typed members below.
    [ConfigurationKeyName("unloadAfter")] public double? UnloadAfterMinutes { get; set; }
    [ConfigurationKeyName("ahp")] public string? AhpValue { get; set; }
    [ConfigurationKeyName("upstreamAcpV2")] public string? UpstreamAcpV2Value { get; set; }
    [ConfigurationKeyName("$schema")] public string? Schema { get; set; }

    internal TimeSpan? UnloadAfter => UnloadAfterMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;
    internal AhpSetting Ahp => AhpSetting.Parse(AhpValue);
    internal IReadOnlySet<string> UpstreamAcpV2 { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal bool RunHosts => Hosts switch
    {
        HostsSetting.On => true,
        HostsSetting.Off => false,
        _ => OperatingSystem.IsWindows() || OperatingSystem.IsLinux(),
    };

    internal (string Project, string Group, string Instance)? CompletionScope =>
        Scope(CompletionProject, CompletionGroup, CompletionInstance);
    internal (string Project, string Group, string Instance)? CompletionObservationScope =>
        Scope(CompletionObserveProject, CompletionObserveGroup, CompletionObserveInstance);
    static (string, string, string)? Scope(string? project, string? group, string? instance) =>
        project is not null && group is not null && instance is not null ? (project, group, instance) : null;

    internal static void ValidateOfferedAgent(string? defaultAgent, string[]? offered)
    {
        if (defaultAgent is { } agent && (!CommandLine.AdapterNames.Contains(agent) || offered is not null && !offered.Contains(agent)))
            throw new UsageException("--default-agent must name an offered agent");
    }

    internal IReadOnlyList<(string Name, string? Value)> ExplicitOptions { get; init; } = [];

    // A conductor defaults to replies, but an older conductor may start a host without the flag.
    internal bool HostedPeerTurnReplies => PeerTurnReplies && ExplicitOptions.Any(x => x.Name == "--peer-turn-replies");

    internal string? UpstreamExecutable(string adapter) =>
        adapter == "claude-acp" ? ClaudeAcpExecutable : CodexAcpExecutable;

    internal List<string> PersistentServiceArguments() => Arguments("--pipe", "--data", "--console");

    internal List<string> Arguments(params string[] except)
    {
        var args = new List<string>();
        foreach (var (name, value) in ExplicitOptions)
        {
            if (except.Contains(name)) continue;
            args.Add(name);
            if (value is not null) args.Add(value);
        }
        return args;
    }

    /// <summary>The adapter's launch arguments and the option portion of its host generation.</summary>
    internal List<string> AdapterArguments(string adapter)
    {
        var args = new List<string>();
        var upstreamV2 = UpstreamAcpV2.Contains(adapter);
        // Emit the default or disabled value so the host computes the same generation.
        if (adapter is "claude" or "codex" || adapter == "claude-acp" && upstreamV2)
            args.Add(PeerTurnReplies ? "--peer-turn-replies" : "--no-peer-turn-replies");
        switch (adapter)
        {
            case "claude":
                Add("--claude-model", ClaudeModel);
                Add("--claude-transport", ClaudeTransport switch { ClaudeTransportSetting.Tui => "tui", ClaudeTransportSetting.Headless => "headless", _ => null });
                Add("--claude-channels", ClaudeChannels switch
                {
                    ClaudeChannelsSetting.Accept => "accept",
                    ClaudeChannelsSetting.Decline => "decline",
                    ClaudeChannelsSetting.Ask => "ask",
                    _ => null,
                });
                if (NoChannel) args.Add("--no-channel");
                break;
            case "omp":
                Add("--omp-executable", OmpExecutable);
                if (NoPeers) args.Add("--no-peers");
                break;
            case "dsh":
                if (NoPeers) args.Add("--no-peers");
                break;
            case "claude-acp" or "codex-acp":
                Add($"--{adapter}-executable", UpstreamExecutable(adapter));
                break;
        }
        if (upstreamV2) args.Add("--upstream-acp-v2");
        return args;

        void Add(string name, string? value)
        {
            if (value is not null)
                args.AddRange([name, value]);
        }
    }
}
