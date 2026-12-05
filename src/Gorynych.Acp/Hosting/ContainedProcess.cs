using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Gorynych.Acp.Hosting;

/// <summary>Owns a child process tree for the lifetime of an adapter.</summary>
public sealed partial class ContainedProcess : IDisposable
{
    readonly Process process;
    SafeFileHandle? job;
    int closed;

    ContainedProcess(Process process, SafeFileHandle? job) { this.process = process; this.job = job; }
    public Process Process => process;

    public static ContainedProcess Start(ProcessStartInfo info)
    {
        SafeFileHandle? job = null;
        if (OperatingSystem.IsWindows())
        {
            job = CreateJobObjectW(0, null);
            if (job.IsInvalid) { var error = Marshal.GetLastPInvokeError(); job.Dispose(); throw new Win32Exception(error); }
            var limits = new ExtendedLimitInformation { Basic = new BasicLimitInformation { LimitFlags = 0x2000 } };
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
            {
                var error = Marshal.GetLastPInvokeError(); job.Dispose(); throw new Win32Exception(error);
            }
        }
        else
        {
            // setsid execs the target as the leader of a fresh session and process group.
            // macOS ships Perl's POSIX::setsid; unlike a shell job-control trick it needs no tty.
            var executable = info.FileName;
            if (!string.IsNullOrEmpty(info.Arguments)) throw new InvalidOperationException("Contained Unix launch requires ArgumentList");
            if (OperatingSystem.IsMacOS())
            {
                const string perl = "/usr/bin/perl";
                if (!File.Exists(perl)) throw new InvalidOperationException("perl is required for a contained process on macOS");
                info.FileName = perl;
                info.ArgumentList.Insert(0, executable);
                info.ArgumentList.Insert(0, "--");
                info.ArgumentList.Insert(0, "use POSIX (); POSIX::setsid() >= 0 or die $!; exec @ARGV or die $!;");
                info.ArgumentList.Insert(0, "-e");
            }
            else
            {
                var setsid = File.Exists("/usr/bin/setsid") ? "/usr/bin/setsid" : "/bin/setsid";
                if (!File.Exists(setsid)) throw new InvalidOperationException("setsid is required for a contained process");
                info.FileName = setsid;
                info.ArgumentList.Insert(0, executable);
            }
        }
        Process? process = null;
        try
        {
            process = Process.Start(info) ?? throw new InvalidOperationException("Contained process did not start");
            // A child started before this assignment, or a host crash in this interval, can escape the job.
            if (job is not null && !AssignProcessToJobObject(job, process.SafeHandle))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "Could not assign process to its job");
            if (job is null)
            {
                // Do not hand out the instance until setsid has run: otherwise an immediate
                // Dispose could signal a group that has not been created yet.
                var until = Stopwatch.StartNew();
                while (GetProcessGroup(process.Id) != process.Id)
                {
                    if (process.HasExited || until.Elapsed > TimeSpan.FromSeconds(5))
                        throw new InvalidOperationException("The child did not establish its process group");
                    Thread.Sleep(10);
                }
            }
            var owned = new ContainedProcess(process, job);
            _ = owned.CloseWhenExitedAsync();
            return owned;
        }
        catch
        {
            if (process is not null)
            {
                if (!OperatingSystem.IsWindows()) _ = Kill(-process.Id, 9);
                try { process.Kill(entireProcessTree: true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception) { }
                process.Dispose();
            }
            job?.Dispose();
            throw;
        }
    }

    async Task CloseWhenExitedAsync()
    {
        try { await process.WaitForExitAsync(); }
        catch (InvalidOperationException) { }
        finally { CloseTree(); }
    }

    void CloseTree()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        if (OperatingSystem.IsWindows()) Interlocked.Exchange(ref job, null)?.Dispose();
        else _ = Kill(-process.Id, 9);
    }

    public void Dispose() => CloseTree();

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct IoCounters { public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount; }
    [StructLayout(LayoutKind.Sequential)]
    struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateJobObjectW(nint attributes, string? name);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimitInformation information, uint length);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int signal);
    [LibraryImport("libc", EntryPoint = "getpgid", SetLastError = true)]
    private static partial int GetProcessGroup(int pid);
}
