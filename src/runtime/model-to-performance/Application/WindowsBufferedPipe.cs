using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Bubo.Performance.Application;

[SupportedOSPlatform("windows")]
internal static class WindowsBufferedPipe
{
    const uint PipeAccessDuplex = 0x00000003;
    const uint FileFlagFirstPipeInstance = 0x00080000;
    const uint FileFlagOverlapped = 0x40000000;
    const uint PipeRejectRemoteClients = 0x00000008;

    internal static NamedPipeServerStream Create(string endpoint)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var userSid = identity.User?.Value ?? throw new InvalidOperationException("The current pipe user has no security identifier.");
        // Use the token owner to interoperate with the .NET CurrentUserOnly client check.
        // Grant access only to the actual user SID, including when the token owner is a group.
        var ownerSid = identity.Owner?.Value ?? userSid;
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor($"O:{ownerSid}D:P(A;;GA;;;{userSid})", 1,
                out var descriptor, IntPtr.Zero))
            throw new IOException("Unable to restrict the buffered pipe to the current user.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        try
        {
            var security = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor
            };
            var handle = CreateNamedPipe("\\\\.\\pipe\\" + endpoint, PipeAccessDuplex | FileFlagOverlapped | FileFlagFirstPipeInstance,
                PipeRejectRemoteClients, 1, 4096, 4096, 0, ref security);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                throw new IOException("Unable to create the machine-local buffered pipe.", new Win32Exception(error));
            }
            try { return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle); }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally { _ = LocalFree(descriptor); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes
    {
        public uint Length;
        public IntPtr Descriptor;
        public int InheritHandle;
    }

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW",
        ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string descriptor, uint revision,
        out IntPtr converted, IntPtr size);

    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", ExactSpelling = true,
        CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafePipeHandle CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInstances,
        uint outBufferSize, uint inBufferSize, uint timeout, ref SecurityAttributes security);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr LocalFree(IntPtr memory);
}
