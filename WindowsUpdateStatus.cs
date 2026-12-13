using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace TrashCleaner;

internal static partial class WindowsUpdateStatus
{
    private static readonly string[] Services = ["wuauserv", "BITS", "TrustedInstaller"];

    public static void EnsureStopped()
    {
        const uint connect = 1;
        const uint queryStatus = 4;
        const uint stopped = 1;
        using ServiceHandle manager = OpenSCManagerW(null, null, connect);
        if (manager.IsInvalid)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        foreach (string name in Services)
        {
            using ServiceHandle service = OpenServiceW(manager, name, queryStatus);
            if (service.IsInvalid)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == 1060)
                    continue;
                throw new Win32Exception(error);
            }

            if (QueryServiceStatus(service, out ServiceStatus status) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            if (status.CurrentState != stopped)
                throw new IOException(LocalText.Get("Pominięto pobrane pakiety. Usługa aktualizacji, transferu lub instalacji jest aktywna."));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    private sealed class ServiceHandle() : SafeHandleZeroOrMinusOneIsInvalid(ownsHandle: true)
    {
        protected override bool ReleaseHandle() => CloseServiceHandle(handle) != 0;
    }

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ServiceHandle OpenSCManagerW(string? machineName, string? databaseName, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial ServiceHandle OpenServiceW(ServiceHandle manager, string name, uint access);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int QueryServiceStatus(ServiceHandle service, out ServiceStatus status);

    [LibraryImport("advapi32.dll")]
    private static partial int CloseServiceHandle(nint service);
}
