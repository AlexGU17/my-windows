param(
    [switch]$ApplyOnly,
    [switch]$InstallTask,
    [switch]$RemoveTask
)

$ErrorActionPreference = "Stop"
$taskName = "H-Orchestra Code Studio - AppContainer NUL Access"
$scriptPath = $PSCommandPath

if ($RemoveTask) {
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    exit 0
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "NUL device ACL setup requires an elevated administrator token."
}

$nativeSource = @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;

public static class HcsNulDeviceAcl_0437747
{
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint ShareRead = 0x00000001;
    private const uint ShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    // FILE_GENERIC_READ | FILE_GENERIC_WRITE | SYNCHRONIZE.
    private const uint NulAccessMask = 0x001201BF;
    private const int SeFileObject = 1;
    private const uint DaclSecurityInformation = 0x00000004;
    private const int AclSizeInformationClass = 2;
    private const byte AccessAllowedAceType = 0;
    private const int GrantAccess = 1;
    private const int TrusteeIsSid = 0;
    private const int TrusteeIsWellKnownGroup = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct AclSizeInformation
    {
        public uint AceCount;
        public uint AclBytesInUse;
        public uint AclBytesFree;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Trustee
    {
        public IntPtr MultipleTrustee;
        public int MultipleTrusteeOperation;
        public int TrusteeForm;
        public int TrusteeType;
        public IntPtr Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExplicitAccess
    {
        public uint AccessPermissions;
        public int AccessMode;
        public uint Inheritance;
        public Trustee Trustee;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetEntriesInAcl(uint count, IntPtr explicitAccessList,
        IntPtr oldAcl, out IntPtr newAcl);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ConvertStringSidToSid(string sid, out IntPtr sidPointer);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetAclInformation(IntPtr acl, out AclSizeInformation information,
        uint informationLength, int informationClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetAce(IntPtr acl, uint index, out IntPtr ace);

    [DllImport("advapi32.dll")]
    private static extern bool EqualSid(IntPtr sid1, IntPtr sid2);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    public static void EnsureAccess()
    {
        // NUL is the Windows device exposed as /dev/null by Git for Windows.
        IntPtr device = CreateFileW(@"\\.\NUL", ReadControl | WriteDac,
            ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (device == new IntPtr(-1))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to open \\\\.\\NUL with READ_CONTROL|WRITE_DAC.");

        IntPtr oldDacl = IntPtr.Zero, securityDescriptor = IntPtr.Zero, newDacl = IntPtr.Zero;
        IntPtr[] sids = new IntPtr[2];
        IntPtr entries = IntPtr.Zero;
        try
        {
            uint error = GetSecurityInfo(device, SeFileObject, DaclSecurityInformation,
                IntPtr.Zero, IntPtr.Zero, out oldDacl, IntPtr.Zero, out securityDescriptor);
            if (error != 0) throw new Win32Exception((int)error, "GetSecurityInfo(\\\\.\\NUL) failed.");

            string[] requiredSids = { "S-1-15-2-1", "S-1-15-2-2" };
            var missing = new List<int>();
            for (int i = 0; i < requiredSids.Length; i++)
            {
                if (!ConvertStringSidToSid(requiredSids[i], out sids[i]))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not resolve SID " + requiredSids[i] + ".");
                if (!HasAllowAce(oldDacl, sids[i], NulAccessMask)) missing.Add(i);
            }

            if (missing.Count > 0)
            {
                int elementSize = Marshal.SizeOf(typeof(ExplicitAccess));
                entries = Marshal.AllocHGlobal(elementSize * missing.Count);
                for (int n = 0; n < missing.Count; n++)
                {
                    int sidIndex = missing[n];
                    var item = new ExplicitAccess
                    {
                        AccessPermissions = NulAccessMask,
                        AccessMode = GrantAccess,
                        Inheritance = 0,
                        Trustee = new Trustee
                        {
                            MultipleTrustee = IntPtr.Zero,
                            MultipleTrusteeOperation = 0,
                            TrusteeForm = TrusteeIsSid,
                            TrusteeType = TrusteeIsWellKnownGroup,
                            Name = sids[sidIndex]
                        }
                    };
                    Marshal.StructureToPtr(item, IntPtr.Add(entries, n * elementSize), false);
                }

                error = SetEntriesInAcl((uint)missing.Count, entries, oldDacl, out newDacl);
                if (error != 0) throw new Win32Exception((int)error, "SetEntriesInAcl failed.");

                error = SetSecurityInfo(device, SeFileObject, DaclSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, newDacl, IntPtr.Zero);
                if (error != 0) throw new Win32Exception((int)error, "SetSecurityInfo for NUL failed.");
            }

            IntPtr verifyDacl = IntPtr.Zero, verifyDescriptor = IntPtr.Zero;
            try
            {
                error = GetSecurityInfo(device, SeFileObject, DaclSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, out verifyDacl, IntPtr.Zero, out verifyDescriptor);
                if (error != 0) throw new Win32Exception((int)error, "NUL DACL read-back failed.");
                for (int i = 0; i < sids.Length; i++)
                    if (!HasAllowAce(verifyDacl, sids[i], NulAccessMask))
                        throw new InvalidOperationException("NUL DACL verification failed for built-in AppContainer group " + requiredSids[i] + ".");
            }
            finally
            {
                if (verifyDescriptor != IntPtr.Zero) LocalFree(verifyDescriptor);
            }
        }
        finally
        {
            if (entries != IntPtr.Zero) Marshal.FreeHGlobal(entries);
            if (newDacl != IntPtr.Zero) LocalFree(newDacl);
            if (securityDescriptor != IntPtr.Zero) LocalFree(securityDescriptor);
            for (int i = 0; i < sids.Length; i++)
                if (sids[i] != IntPtr.Zero) LocalFree(sids[i]);
            CloseHandle(device);
        }
    }

    private static bool HasAllowAce(IntPtr acl, IntPtr expectedSid, uint requestedMask)
    {
        if (acl == IntPtr.Zero) return false;
        AclSizeInformation info;
        if (!GetAclInformation(acl, out info, (uint)Marshal.SizeOf(typeof(AclSizeInformation)), AclSizeInformationClass))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "GetAclInformation failed.");

        for (uint i = 0; i < info.AceCount; i++)
        {
            IntPtr ace;
            if (!GetAce(acl, i, out ace)) throw new Win32Exception(Marshal.GetLastWin32Error(), "GetAce failed.");
            if (Marshal.ReadByte(ace, 0) != AccessAllowedAceType) continue;
            uint mask = unchecked((uint)Marshal.ReadInt32(ace, 4));
            IntPtr sid = IntPtr.Add(ace, 8);
            if (EqualSid(sid, expectedSid) && (mask & requestedMask) == requestedMask) return true;
        }
        return false;
    }
}
'@

if (-not ("HcsNulDeviceAcl_0437747" -as [type])) {
    Add-Type -TypeDefinition $nativeSource -Language CSharp
}
[HcsNulDeviceAcl_0437747]::EnsureAccess()
Write-Output "PASS: NUL DACL grants only the required standard read/write mask to the AppContainer package groups; unrelated ACEs were preserved."

if ($InstallTask) {
    $powerShell = Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe"
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + $scriptPath + '" -ApplyOnly'
    $action = New-ScheduledTaskAction -Execute $powerShell -Argument $arguments
    $trigger = New-ScheduledTaskTrigger -AtStartup
    $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Description "Restore AppContainer access to the Windows NUL device for Git and process tools." -Force | Out-Null
    Write-Output "PASS: SYSTEM startup repair task registered: $taskName"
}
