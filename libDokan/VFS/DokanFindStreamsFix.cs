using DokanNet;
using Serilog;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace libDokan.VFS
{
    //Lists alternate data streams without DokanNet 2.3.0.3's crash.
    //
    //DokanNet 2.3.0.3, the latest release, hands Dokan's stream-list callback (PFillFindStreamData) the operation's
    //DokanFileInfo where Dokan expects the FindStreamContext it passed in (DokanOperationProxy.AddFindStreamDataTo).
    //The first stream a FindStreams returns therefore crashes the process with an access violation. dokan-dotnet fixed
    //it on 2026-09-29 (#395, "pass FindStreamContext to the fill callback"); no release has the fix yet.
    //
    //Until one does, this replaces the FindStreams entry of the callback table that DokanNet gave dokan2.dll with a
    //callback that passes the context back unchanged, as the fix does. dokany keeps the table's pointer
    //(dokanInstance->DokanOperations = DokanOperations) and calls through it, so the new entry takes effect at once.
    //
    //Like DokanRawContext, it reaches into DokanNet internals: the instance's DokanOperations property (a SafeBuffer
    //over the native DOKAN_OPERATIONS) and that struct's layout, and checks both first. Anything unexpected leaves
    //DokanNet's own entry in place. That entry reaches DokanVFS.FindStreams, which answers NotImplemented while DokanNet
    //is broken, so the worst case is streams that open by name but aren't listed - never a crash. A DokanNet newer than
    //2.3.0.3 turns all of this off (DokanNetIsBroken), and the file can then be deleted.
    public static unsafe class DokanFindStreamsFix
    {
        /// <summary>True while DokanNet's own FindStreams path crashes on any stream (2.3.0.3 and earlier).</summary>
        public static readonly bool DokanNetIsBroken = typeof(DokanInstance).Assembly.GetName().Version is { } version && version <= new Version(2, 3, 0, 3);

        //the dokany DOKAN_OPERATIONS: 25 function pointers, FindStreams the last
        const int OperationCount = 25;
        const int FindStreamsIndex = 24;

        static DokanVFS? target;

        /// <summary>
        /// Points the mounted instance's FindStreams at <see cref="FindStreams"/>, which lists <paramref name="vfs"/>'s
        /// streams. Returns false, having changed nothing, if DokanNet isn't the broken version or its internals don't
        /// look as expected. One VFS per process: a second call replaces the first's target.
        /// </summary>
        [DynamicDependency("DokanOperations", "DokanNet.DokanInstance", "DokanNet")]
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.NonPublicFields, "DokanNet.Native.DOKAN_OPERATIONS", "DokanNet")]
        [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode", Justification = "The members are kept by the DynamicDependency attributes above.")]
        [UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers", Justification = "The members are kept by the DynamicDependency attributes above.")]
        public static bool TryInstall(DokanInstance instance, DokanVFS vfs)
        {
            if (!DokanNetIsBroken) return false;

            try
            {
                var property = typeof(DokanInstance).GetProperty("DokanOperations", BindingFlags.Instance | BindingFlags.NonPublic);
                if (property?.GetValue(instance) is not SafeBuffer operations)
                {
                    Log.Warning("Alternate data streams open by name but won't be listed: DokanNet's callback table wasn't found where expected.");
                    return false;
                }

                var operationsType = typeof(DokanInstance).Assembly.GetType("DokanNet.Native.DOKAN_OPERATIONS");
                if (operationsType == null
                    || Marshal.SizeOf(operationsType) != OperationCount * IntPtr.Size
                    || (int)Marshal.OffsetOf(operationsType, "FindStreams") != FindStreamsIndex * IntPtr.Size
                    || operations.ByteLength < (ulong)(OperationCount * IntPtr.Size))
                {
                    Log.Warning("Alternate data streams open by name but won't be listed: DokanNet's callback table isn't laid out as expected.");
                    return false;
                }

                var addedRef = false;
                operations.DangerousAddRef(ref addedRef);
                try
                {
                    var slot = (nint*)((byte*)operations.DangerousGetHandle() + FindStreamsIndex * IntPtr.Size);
                    if (*slot == 0)
                    {
                        Log.Warning("Alternate data streams open by name but won't be listed: DokanNet registered no FindStreams callback.");
                        return false;
                    }

                    Volatile.Write(ref target, vfs);
                    Interlocked.Exchange(ref *slot, (nint)(delegate* unmanaged[Stdcall]<char*, nint, nint, nint, int>)&FindStreams);
                }
                finally
                {
                    if (addedRef) operations.DangerousRelease();
                }

                Log.Debug("Listing alternate data streams through clonezilla-util's own FindStreams callback (DokanNet 2.3.0.3's crashes).");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning($"Alternate data streams open by name but won't be listed: replacing DokanNet's FindStreams callback failed ({ex.Message}).");
                return false;
            }
        }

        //NTSTATUS (DOKAN_CALLBACK *FindStreams)(LPCWSTR FileName, PFillFindStreamData FillFindStreamData,
        //                                       PVOID FindStreamContext, PDOKAN_FILE_INFO DokanFileInfo)
        //BOOL (WINAPI *PFillFindStreamData)(PWIN32_FIND_STREAM_DATA, PVOID FindStreamContext): FALSE when the buffer is full.
        //An exception must not escape a native callback, so everything is caught.
        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        static int FindStreams(char* fileName, nint fillFindStreamData, nint findStreamContext, nint dokanFileInfo)
        {
            try
            {
                var vfs = Volatile.Read(ref target);
                if (vfs == null || fileName == null || fillFindStreamData == 0) return unchecked((int)(long)DokanResult.NotImplemented);

                var status = vfs.ListStreams(new string(fileName), out var streams);
                if (status != DokanResult.Success) return unchecked((int)(long)status);

                var fill = (delegate* unmanaged[Stdcall]<Win32FindStreamData*, nint, int>)fillFindStreamData;
                foreach (var stream in streams)
                {
                    Win32FindStreamData data = default;
                    data.StreamSize = stream.Length;
                    var name = stream.Name.AsSpan(0, Math.Min(stream.Name.Length, Win32FindStreamData.NameChars - 1));
                    name.CopyTo(new Span<char>(data.StreamName, Win32FindStreamData.NameChars));
                    if (fill(&data, findStreamContext) == 0) return unchecked((int)(long)NtStatus.BufferOverflow);
                }
                return unchecked((int)(long)DokanResult.Success);
            }
            catch (Exception ex)
            {
                try { Log.Error(ex, "Listing alternate data streams failed."); } catch { }
                return unchecked((int)0xC0000001);   //STATUS_UNSUCCESSFUL
            }
        }

        //WIN32_FIND_STREAM_DATA: LARGE_INTEGER StreamSize; WCHAR cStreamName[MAX_PATH + 36]
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FindStreamData
        {
            public const int NameChars = 260 + 36;
            public long StreamSize;
            public fixed char StreamName[NameChars];
        }
    }
}
