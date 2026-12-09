using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Gorynych.Service;

internal static class DoctorWindowsSessions
{
    internal sealed record Session(int Id, string State);
    [StructLayout(LayoutKind.Sequential)]
    struct WtsSession { public int Id; public IntPtr Station; public int State; }
    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Enumerate(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool Query(IntPtr server, int session, int information, out IntPtr buffer, out int bytes);
    [DllImport("wtsapi32.dll", EntryPoint = "WTSFreeMemory")]
    static extern void Free(IntPtr memory);

    static string Read(int id, int field)
    {
        if (!Query(IntPtr.Zero, id, field, out var buffer, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return Marshal.PtrToStringUni(buffer) ?? ""; } finally { Free(buffer); }
    }

    internal static IReadOnlyList<Session> EnumerateCurrentUser()
    {
        if (!OperatingSystem.IsWindows()) return [];
        if (!Enumerate(IntPtr.Zero, 0, 1, out var pointer, out var count)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var rows = new List<(int Id, int State)>(); var size = Marshal.SizeOf<WtsSession>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<WtsSession>(IntPtr.Add(pointer, i * size));
                rows.Add((row.Id, row.State));
            }
            return Filter(rows, Environment.UserName, Environment.UserDomainName, Read);
        }
        finally { Free(pointer); }
    }

    internal static IReadOnlyList<Session> Filter(IEnumerable<(int Id, int State)> rows, string user, string domain, Func<int, int, string> read)
    {
        var result = new List<Session>();
        foreach (var row in rows)
        {
            try
            {
                if (!string.Equals(read(row.Id, 5), user, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(read(row.Id, 7), domain, StringComparison.OrdinalIgnoreCase)) continue;
            }
            catch (Win32Exception) { continue; } // A session can disappear during enumeration.
            string state = row.State switch { 0 => "Active", 1 => "Connected", 2 => "ConnectQuery", 3 => "Shadow", 4 => "Disconnected", 5 => "Idle", 6 => "Listen", 7 => "Reset", 8 => "Down", 9 => "Init", _ => "Unknown" };
            result.Add(new(row.Id, state));
        }
        return result;
    }

    internal static DoctorCommand.Check Describe(int current, IReadOnlyList<Session> sessions, int? lastResult)
    {
        var risk = sessions.Any(s => s.Id != current && s.State is "Disconnected" or "Down") ||
            lastResult is { } result && unchecked((uint)result) == 0xC0000142;
        var others = sessions.Where(s => s.Id != current).ToArray();
        var currentLabel = "current session " + current + (current == 0 ? " (services/ssh)" : "");
        var value = currentLabel + "; " + (others.Length == 0 ? "no other sessions of this user" :
            $"{others.Length} other {(others.Length == 1 ? "session" : "sessions")} of this user: " +
            string.Join(", ", others.Select(s => $"{s.Id} {s.State.ToLowerInvariant()}")));
        return new("windows-sessions", risk ? "warn" : "ok", null, value,
            risk ? "A disconnected or dead session can make the logon task start in a dead session. End that session or reboot." : null,
            new JsonObject { ["currentSessionId"] = current, ["sessions"] = new JsonArray(sessions.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = s.State }).ToArray()) });
    }
}
