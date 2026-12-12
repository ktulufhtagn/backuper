using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Backuper.Services;

internal static class VolumeShadowCopy
{
    private const int FileShareBackup = 0x10;
    private const int CopyBackup = 5;
    private const int AsyncPending = 0x00042309;
    private const int AsyncFinished = 0x0004230A;
    private const int AsyncCancelled = 0x0004230B;
    private const string VolumePrefix = @"\\?\Volume{";

    internal static Task<T> ReadAsync<T>(
        string sourcePath, Func<string, Task<T>> read, CancellationToken cancellationToken) =>
        // Keep the COM requester alive on one MTA thread until the copy has exited.
        Task.Factory.StartNew(() => Read(sourcePath, read, cancellationToken), cancellationToken,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private static T Read<T>(string sourcePath, Func<string, Task<T>> read, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (volume, relativePath) = ResolveSource(sourcePath);
        Check(CoInitializeEx(IntPtr.Zero, 0), "initialize COM");
        try
        {
            Check(CreateVssBackupComponents(out var requester), "initialize the snapshot requester");
            try
            {
                var shadowRoot = CreateSnapshot(requester, volume, cancellationToken);
                var source = shadowRoot.TrimEnd('\\') + "\\" + relativePath;
                if (!Directory.Exists(source))
                    throw new IOException("VSS created a snapshot, but the source directory could not be read from it.");

                cancellationToken.ThrowIfCancellationRequested();
                return read(source).GetAwaiter().GetResult();
            }
            finally
            {
                // VSS releases this requester's nonpersistent snapshot when the requester is released.
                Marshal.Release(requester);
            }
        }
        finally { CoUninitialize(); }
    }

    private static (string Volume, string RelativePath) ResolveSource(string sourcePath)
    {
        var source = Path.GetFullPath(sourcePath, AppContext.BaseDirectory);
        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException("VSS requires an existing source directory on a local volume.");

        const uint backupSemantics = 0x02000000;
        using var directory = CreateFileW(source, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero,
            FileMode.Open, backupSemantics, IntPtr.Zero);
        if (directory.IsInvalid)
            throw new IOException("Could not open the source directory for VSS.", new Win32Exception());

        // A handle resolves mapped paths and junctions before identifying their backing volume.
        const uint volumeNameGuid = 1;
        var path = new StringBuilder(32768);
        var length = GetFinalPathNameByHandleW(directory, path, (uint)path.Capacity, volumeNameGuid);
        if (length == 0 || length >= path.Capacity)
            throw new IOException("VSS could not identify a local volume for the source directory.", new Win32Exception());

        var resolved = path.ToString();
        if (!resolved.StartsWith(VolumePrefix, StringComparison.OrdinalIgnoreCase))
            throw new IOException("VSS requires a source directory on a local Windows volume.");
        var separator = resolved.IndexOf('\\', VolumePrefix.Length);
        if (separator < 0)
            throw new IOException("VSS requires a source directory on a local Windows volume.");

        return (resolved[..(separator + 1)], resolved[(separator + 1)..]);
    }

    private static string CreateSnapshot(IntPtr requester, string volume, CancellationToken cancellationToken)
    {
        Check(Method<InitializeBackup>(requester, 5)(requester, IntPtr.Zero), "initialize the backup");
        Check(Method<SetContext>(requester, 35)(requester, FileShareBackup), "set the snapshot context");
        Check(Method<SetBackupState>(requester, 6)(requester, false, false, CopyBackup, false), "set the backup type");
        Check(Method<StartSnapshotSet>(requester, 36)(requester, out _), "start the snapshot set");
        Check(Method<AddToSnapshotSet>(requester, 37)(requester, volume, Guid.Empty, out var snapshot), "add the source volume");
        cancellationToken.ThrowIfCancellationRequested();
        Check(Method<DoSnapshotSet>(requester, 38)(requester, out var operation), "start snapshot creation");
        try { WaitForSnapshot(operation, cancellationToken); }
        finally { Marshal.Release(operation); }

        Check(Method<GetSnapshotProperties>(requester, 42)(requester, snapshot, out var properties), "read the snapshot path");
        try
        {
            return Marshal.PtrToStringUni(properties.DeviceObject)
                ?? throw new IOException("VSS returned an empty snapshot path.");
        }
        finally { FreeSnapshotProperties(ref properties); }
    }

    private static void WaitForSnapshot(IntPtr operation, CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        var query = Method<QueryStatus>(operation, 5);
        while (true)
        {
            if (cancellationToken.IsCancellationRequested || started.Elapsed >= TimeSpan.FromMinutes(2))
            {
                _ = Method<CancelOperation>(operation, 3)(operation);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("VSS did not create the snapshot within two minutes.");
            }

            Check(query(operation, out var status, IntPtr.Zero), "check snapshot creation");
            Check(status, "create the snapshot");
            if (status == AsyncFinished) return;
            if (status == AsyncCancelled) throw new IOException("Windows cancelled VSS snapshot creation.");
            if (status != AsyncPending) throw new IOException($"VSS returned an unexpected snapshot status (0x{status:X8}).");
            cancellationToken.WaitHandle.WaitOne(200);
        }
    }

    private static void Check(int result, string action)
    {
        if (result >= 0) return;
        var reason = unchecked((uint)result) switch
        {
            0x80070005 => " The backup service account needs Windows backup permissions.",
            0x8004230C => " The source volume does not support this type of snapshot.",
            0x80042316 => " Another snapshot is already being created.",
            0x8004231F => " Windows reported insufficient shadow copy storage.",
            _ => ""
        };
        throw new IOException($"VSS could not {action} (0x{result:X8}).{reason}", Marshal.GetExceptionForHR(result));
    }

    // Slot positions are defined by IVssBackupComponents in vsbackup.h and IVssAsync in vss.h.
    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int InitializeBackup(IntPtr self, IntPtr xml);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetContext(IntPtr self, int context);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetBackupState(IntPtr self, [MarshalAs(UnmanagedType.U1)] bool selectComponents,
        [MarshalAs(UnmanagedType.U1)] bool bootable, int backupType, [MarshalAs(UnmanagedType.U1)] bool partialFiles);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int StartSnapshotSet(IntPtr self, out Guid snapshotSet);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int AddToSnapshotSet(IntPtr self, string volume, Guid provider, out Guid snapshot);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DoSnapshotSet(IntPtr self, out IntPtr operation);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CancelOperation(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int QueryStatus(IntPtr self, out int result, IntPtr reserved);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetSnapshotProperties(IntPtr self, Guid snapshot, out SnapshotProperties properties);

    [StructLayout(LayoutKind.Sequential)]
    private struct SnapshotProperties
    {
        public Guid SnapshotId;
        public Guid SnapshotSetId;
        public int SnapshotCount;
        public IntPtr DeviceObject;
        public IntPtr OriginalVolume;
        public IntPtr OriginMachine;
        public IntPtr ServiceMachine;
        public IntPtr ExposedName;
        public IntPtr ExposedPath;
        public Guid ProviderId;
        public int Attributes;
        public long CreationTimestamp;
        public int Status;
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
    [DllImport("vssapi.dll", EntryPoint = "CreateVssBackupComponentsInternal", ExactSpelling = true)]
    private static extern int CreateVssBackupComponents(out IntPtr requester);
    [DllImport("vssapi.dll", EntryPoint = "VssFreeSnapshotPropertiesInternal", ExactSpelling = true)]
    private static extern void FreeSnapshotProperties(ref SnapshotProperties properties);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint length, uint flags);
}
