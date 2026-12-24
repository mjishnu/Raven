using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Security.AccessControl;
using System.Security.Principal;
using Raven.Updater;

namespace Raven.Tests.Updates;

public sealed partial class SelfUpdateSignalTests
{
    [Fact]
    public void MaintenanceSignal_IsVisibleInTheGlobalNamespace()
    {
        using var signal = new UpdaterRuntime().OpenMaintenanceSignal();
        var name = SelfUpdateFiles.InterlockName;
        var globalName = @"Global\" + name[(name.IndexOf('\\') + 1)..];
        var found = Mutex.TryOpenExisting(globalName, out var opened);
        using (opened)
            Assert.True(found, "An update must block launches from other Windows sessions.");
    }

    [Fact]
    public void MaintenanceSignal_AllowsOtherAuthenticatedUsersToCoordinateWithoutChangingItsSecurity()
    {
        using var signal = (Mutex)new UpdaterRuntime().OpenMaintenanceSignal();
        var authenticated = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var rules = signal.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier))
            .Cast<MutexAccessRule>().Where(rule => rule.IdentityReference == authenticated
                && rule.AccessControlType == AccessControlType.Allow).ToArray();
        const MutexRights coordination = MutexRights.Synchronize | MutexRights.Modify;

        Assert.Contains(rules, rule => (rule.MutexRights & coordination) == coordination);
        Assert.DoesNotContain(rules, rule => (rule.MutexRights & (MutexRights.ChangePermissions | MutexRights.TakeOwnership)) != 0);
    }

    [Fact]
    public void MaintenanceSignal_KeepsAdmissionClosedUntilTheLastHandleCloses()
    {
        var runtime = new UpdaterRuntime();
        Assert.False(SelfUpdateFiles.IsUpdateActive());
        IDisposable? parent = runtime.AcquireInterlock();
        try
        {
            using var copyHelper = runtime.OpenMaintenanceSignal();
            Assert.True(SelfUpdateFiles.IsUpdateActive());
            parent.Dispose();
            parent = null;
            Assert.True(SelfUpdateFiles.IsUpdateActive());
        }
        finally { parent?.Dispose(); }
        Assert.False(SelfUpdateFiles.IsUpdateActive());
    }

    [Fact]
    public unsafe void MaintenanceSignal_ExplicitlyAllowsMediumIntegrityCoordination()
    {
        using var signal = (Mutex)new UpdaterRuntime().OpenMaintenanceSignal();
        const uint labelSecurityInformation = 0x10;
        _ = GetKernelObjectSecurity(signal.SafeWaitHandle, labelSecurityInformation, null, 0, out var needed);
        var bytes = new byte[needed];
        fixed (byte* buffer = bytes)
            Assert.True(GetKernelObjectSecurity(signal.SafeWaitHandle, labelSecurityInformation, buffer, needed, out _));
        var descriptor = new RawSecurityDescriptor(bytes, 0);
        Assert.NotNull(descriptor.SystemAcl);
        var label = Assert.Single(descriptor.SystemAcl.Cast<GenericAce>());
        var ace = new byte[label.BinaryLength];
        label.GetBinaryForm(ace, 0);

        Assert.Equal(0x11, ace[0]); // SYSTEM_MANDATORY_LABEL_ACE_TYPE
        Assert.Equal("S-1-16-8192", new SecurityIdentifier(ace, 8).Value); // Medium integrity
        Assert.Equal(1, BitConverter.ToInt32(ace, 4) & 1); // SYSTEM_MANDATORY_LABEL_NO_WRITE_UP
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetKernelObjectSecurity(SafeWaitHandle handle, uint requestedInformation,
        byte* securityDescriptor, uint length, out uint lengthNeeded);
}
