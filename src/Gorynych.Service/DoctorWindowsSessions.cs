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
            var result = new List<Session>(); var size = Marshal.SizeOf<WtsSession>();
            var user = Environment.UserName; var domain = Environment.UserDomainName;
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<WtsSession>(IntPtr.Add(pointer, i * size));
                if (!string.Equals(Read(row.Id, 5), user, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Read(row.Id, 7), domain, StringComparison.OrdinalIgnoreCase)) continue;
                string state = row.State switch { 0 => "Active", 1 => "Connected", 2 => "ConnectQuery", 3 => "Shadow", 4 => "Disconnected", 5 => "Idle", 6 => "Listen", 7 => "Reset", 8 => "Down", 9 => "Init", _ => "Unknown" };
                result.Add(new(row.Id, state));
            }
            return result;
        }
        finally { Free(pointer); }
    }

    internal static DoctorCommand.Check Describe(int current, IReadOnlyList<Session> sessions, int? lastResult)
    {
        var risk = sessions.Any(s => s.Id != current && s.State is "Disconnected" or "Down") ||
            lastResult is { } result && unchecked((uint)result) == 0xC0000142;
        var others = sessions.Where(s => s.Id != current).ToArray();
        var value = "current session " + current + "; " + (others.Length == 0 ? "no other sessions of this user" : string.Join(", ", others.Select(s => $"{s.Id} {s.State}")));
        return new("windows-sessions", risk ? "warn" : "ok", null, value,
            risk ? "A disconnected or dead session can make the logon task start in a dead session. End that session or reboot." : null,
            new JsonObject { ["currentSessionId"] = current, ["sessions"] = new JsonArray(sessions.Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["state"] = s.State }).ToArray()) });
    }
}
