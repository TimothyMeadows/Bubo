# Run only the gated Node fixture. Its stdin stays empty until the job owns it.
param([Parameter(Mandatory)][string]$Node, [Parameter(Mandatory)][string]$Fixture)
$ErrorActionPreference = 'Stop'
$request = [Console]::In.ReadToEnd()
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class ContactJob {
    [DllImport("kernel32.dll", SetLastError=true)] public static extern IntPtr CreateJobObjectW(IntPtr attributes, IntPtr name);
    [DllImport("kernel32.dll", SetLastError=true)] public static extern bool SetInformationJobObject(IntPtr job, int kind, byte[] data, int size);
    [DllImport("kernel32.dll", SetLastError=true)] public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool member);
    [DllImport("kernel32.dll", SetLastError=true)] public static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll", SetLastError=true)] public static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool QueryInformationJobObject(IntPtr job, int kind, [Out] byte[] data, int size, IntPtr returned);

    public static uint Active(IntPtr job) {
        // JOBOBJECT_BASIC_ACCOUNTING_INFORMATION.ActiveProcesses
        var data = new byte[48];
        if (!QueryInformationJobObject(job, 1, data, data.Length, IntPtr.Zero))
            throw new Win32Exception();
        return BitConverter.ToUInt32(data, 40);
    }

    public static bool Contains(IntPtr job, IntPtr process) {
        bool member;
        if (!IsProcessInJob(process, job, out member)) throw new Win32Exception();
        return member;
    }

    public static bool OnlyExitedWorker(IntPtr job, int worker) {
        // A signalled process handle can precede the job accounting update.
        // More than one PID won't fit, so a partial result fails closed.
        var data = new byte[16];
        if (!QueryInformationJobObject(job, 3, data, data.Length, IntPtr.Zero)) return false;
        uint count = BitConverter.ToUInt32(data, 4);
        return BitConverter.ToUInt32(data, 0) == count &&
            (count == 0 || (count == 1 && BitConverter.ToInt64(data, 8) == worker));
    }
}
'@

if ([IntPtr]::Size -ne 8) { throw 'Contact review requires a 64-bit Windows supervisor.' }
$job = [ContactJob]::CreateJobObjectW([IntPtr]::Zero, [IntPtr]::Zero)
if ($job -eq [IntPtr]::Zero) { throw 'Cannot create contact review job.' }
$assigned = $false
$verified = $false
$failure = $null
try {
    # JOBOBJECT_EXTENDED_LIMIT_INFORMATION.BasicLimitInformation.LimitFlags
    $limits = New-Object byte[] 144
    [BitConverter]::GetBytes([uint32]0x2000).CopyTo($limits, 16) # KILL_ON_JOB_CLOSE
    if (![ContactJob]::SetInformationJobObject($job, 9, $limits, $limits.Length)) { throw 'Cannot contain contact review.' }
    $info = New-Object System.Diagnostics.ProcessStartInfo
    $info.FileName = $Node
    $info.Arguments = '"' + $Fixture + '" --owned-worker'
    $info.UseShellExecute = $false
    # Inherit the already-hidden supervisor console. CREATE_NO_WINDOW would
    # asynchronously add a separate conhost to the gated worker's job.
    $info.CreateNoWindow = $false
    $info.RedirectStandardInput = $true
    $worker = [Diagnostics.Process]::Start($info)
    $assigned = [ContactJob]::AssignProcessToJobObject($job, $worker.Handle)
    if (!$assigned) { throw 'Cannot assign contact review worker.' }
    $count = [ContactJob]::Active($job)
    if ($worker.HasExited -or $count -ne 1 -or ![ContactJob]::Contains($job, $worker.Handle)) {
        throw "Cannot verify contact review worker ownership. PID $($worker.Id), exited $($worker.HasExited), job count $count."
    }
    $worker.StandardInput.Write($request)
    $worker.StandardInput.Close()
    if (!$worker.WaitForExit(120000)) { throw 'Contact review worker timed out.' }
    if ($worker.ExitCode -ne 0) { throw 'Contact review worker failed.' }
    $accounting = [Diagnostics.Stopwatch]::StartNew()
    while ([ContactJob]::Active($job) -ne 0) {
        if (![ContactJob]::OnlyExitedWorker($job, $worker.Id)) { throw 'Contact review worker left owned processes.' }
        if ($accounting.ElapsedMilliseconds -ge 1000) { throw 'Contact worker exit accounting unverified.' }
        Start-Sleep -Milliseconds 25
    }
    $verified = $true
} catch {
    $failure = $_.Exception.Message
} finally {
    try {
        if ($assigned -and !$verified) {
            if (![ContactJob]::TerminateJobObject($job, 1)) { throw 'Cannot terminate contact review job.' }
            $clock = [Diagnostics.Stopwatch]::StartNew()
            while ([ContactJob]::Active($job) -ne 0) {
                if ($clock.ElapsedMilliseconds -ge 10000) { throw 'Contact review retirement unverified.' }
                Start-Sleep -Milliseconds 25
            }
            [Console]::Error.WriteLine('Failed contact review job verified empty.')
        } elseif (!$assigned -and $worker) {
            $worker.StandardInput.Close()
            if (!$worker.WaitForExit(2000)) { $worker.Kill() }
        }
    } finally {
        if (![ContactJob]::CloseHandle($job)) { throw 'Cannot close contact review job.' }
    }
}
# Exit 3 is reserved for a failed run with independently verified retirement.
# Uncertain ownership or cleanup must never authorize removal of the profile.
if ($assigned) { [Console]::WriteLine('CONTACT_JOB_EMPTY') }
if (!$verified) {
    [Console]::Error.WriteLine($failure)
    if ($assigned) { exit 3 }
    exit 1
}
