using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace TrashCleaner;

internal static unsafe partial class WindowsFiles
{
    private const uint ReadControl = 0x00020000;
    private const uint WriteDacl = 0x00040000;
    private const uint OwnerInformation = 1;
    private const uint DaclInformation = 4;

    internal static SafeFileHandle OpenForDelete(SafeFileHandle parent, string name, Metadata expected, bool repairPermissions)
    {
        try
        {
            return OpenChild(parent, name, expected.IsDirectory, forDelete: true);
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 5 && repairPermissions && !expected.IsDirectory
            && expected.LinkCount == 1)
        {
            return OpenWithOwnerPermission(parent, name, expected);
        }
    }

    private static SafeFileHandle OpenWithOwnerPermission(SafeFileHandle parent, string name, Metadata expected)
    {
        using SafeFileHandle security = OpenFileSecurity(parent, name, expected);
        byte[] original = ReadSecurity(security);
        RawSecurityDescriptor descriptor = PrepareOwnerRepair(original) ?? throw new Win32Exception(5);

        byte[] temporary = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(temporary, 0);
        SetDacl(security, temporary);
        SafeFileHandle? deletion = null;
        try
        {
            try
            {
                deletion = OpenChild(parent, name, directory: false, forDelete: true);
                VerifySingleFile(deletion, expected);
            }
            finally
            {
                // A handle keeps its granted DELETE access after the original DACL is restored.
                try
                {
                    SetDacl(security, original);
                }
                catch (Win32Exception error)
                {
                    throw new IOException(LocalText.Format($"Nie udało się przywrócić uprawnień pliku. {LocalText.Error(error)}"), error);
                }
            }

            return deletion!;
        }
        catch
        {
            deletion?.Dispose();
            throw;
        }
    }

    internal static bool CanRetryOwnedFilePermission(SafeFileHandle parent, string name, Metadata expected)
    {
        try
        {
            using SafeFileHandle security = OpenFileSecurity(parent, name, expected);
            // This changes only the in-memory descriptor. Actual repair requires confirmation.
            return PrepareOwnerRepair(ReadSecurity(security)) is not null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SafeFileHandle OpenFileSecurity(SafeFileHandle parent, string name, Metadata expected)
    {
        SafeFileHandle security = OpenChild(parent, name, directory: false, forDelete: false, ignoreCase: false,
            ReadControl | WriteDacl, SharedRead | SharedDelete);
        try
        {
            VerifySingleFile(security, expected);
            return security;
        }
        catch
        {
            security.Dispose();
            throw;
        }
    }

    private static RawSecurityDescriptor? PrepareOwnerRepair(byte[] original)
    {
        RawSecurityDescriptor descriptor = new(original, 0);
        using WindowsIdentity identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return identity.User is SecurityIdentifier user && descriptor.Owner is SecurityIdentifier owner && user.Equals(owner) &&
            descriptor.DiscretionaryAcl is RawAcl acl && RemoveDeleteDenial(acl, user) ? descriptor : null;
    }

    private static void VerifySingleFile(SafeFileHandle handle, Metadata expected)
    {
        Metadata current = ReadMetadata(handle);
        if (!current.Matches(expected) || current.LinkCount != 1)
            throw new IOException(LocalText.Get("Plik zmienił się od skanowania albo ma dowiązanie twarde."));
    }

    private static bool RemoveDeleteDenial(RawAcl acl, SecurityIdentifier user)
    {
        bool changed = false;
        for (int index = acl.Count - 1; index >= 0; index--)
        {
            if (acl[index] is not CommonAce ace || ace.AceQualifier != AceQualifier.AccessDenied
                || (ace.AceFlags & (AceFlags.Inherited | AceFlags.InheritOnly)) != 0 || ace.IsCallback
                || !user.Equals(ace.SecurityIdentifier) || (ace.AccessMask & DeleteAccess) == 0)
                continue;

            ace.AccessMask &= ~(int)DeleteAccess;
            if (ace.AccessMask == 0)
                acl.RemoveAce(index);
            changed = true;
        }

        return changed;
    }

    private static byte[] ReadSecurity(SafeFileHandle file)
    {
        const uint information = OwnerInformation | DaclInformation;
        _ = GetKernelObjectSecurity(file, information, null, 0, out uint size);
        if (size is 0 or > 131072)
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        byte[] buffer = new byte[size];
        fixed (byte* bytes = buffer)
        {
            if (GetKernelObjectSecurity(file, information, bytes, size, out _) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return buffer;
    }

    private static void SetDacl(SafeFileHandle file, byte[] descriptor)
    {
        fixed (byte* bytes = descriptor)
        {
            if (SetKernelObjectSecurity(file, DaclInformation, bytes) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int GetKernelObjectSecurity(SafeFileHandle handle, uint information, byte* descriptor,
        uint length, out uint required);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    private static partial int SetKernelObjectSecurity(SafeFileHandle handle, uint information, byte* descriptor);
}
