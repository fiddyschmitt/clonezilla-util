using DokanNet;
using libDokan.VFS;
using libVFS;
using libVFS.Files;
using libVFS.Folders;
using libVFS.Serving;
using Serilog;
using Serilog.Events;
using System.Globalization;
using System.Security.AccessControl;
using static DokanNet.FormatProviders;
using FileAccess = DokanNet.FileAccess;

namespace libDokan
{
    /// <summary>
    /// Serves a virtual file system's tree (libVFS) through Dokan: each callback of the driver is answered from the
    /// tree, and a client's handle reads through a <see cref="FileHandle"/>. Nothing here knows what the tree holds.
    /// </summary>
    public class DokanVFS(string volumeLabel, RootFolder root) : IDokanOperations
    {
        readonly RootFolder Root = root;
        private readonly string VolumeLabel = volumeLabel;
        private const FileAccess DataAccess = FileAccess.ReadData | FileAccess.WriteData | FileAccess.AppendData |
                                      FileAccess.Execute |
                                      FileAccess.GenericExecute | FileAccess.GenericWrite |
                                      FileAccess.GenericRead;

        private const FileAccess DataWriteAccess = FileAccess.WriteData | FileAccess.AppendData |
                                                   FileAccess.Delete |
                                                   FileAccess.GenericWrite;

        protected static NtStatus Trace(string method, string? fileName, IDokanFileInfo? info, NtStatus result, params object?[] parameters)
        {
            //skip all the message construction when Debug logging is off (no-op while the global level is Debug, but free future-proofing)
            if (!Log.IsEnabled(LogEventLevel.Debug)) return result;

            var extraParameters = parameters != null && parameters.Length > 0
                ? ", " + string.Join(", ", parameters.Select(x => string.Format(DefaultFormatProvider, "{0}", x)))
                : string.Empty;

            Log.Debug(DokanFormat($"{method}('{fileName}', {info}{extraParameters}) -> {result}"));

            return result;
        }

        private static NtStatus Trace(string method, string fileName, IDokanFileInfo info,
            FileAccess access, FileShare share, FileMode mode, FileOptions options, FileAttributes attributes,
            NtStatus result)
        {
            if (!Log.IsEnabled(LogEventLevel.Debug)) return result;

            Log.Debug(
                DokanFormat(
                    $"{method}('{fileName}', {info}, [{access}], [{share}], [{mode}], [{options}], [{attributes}]) -> {result}"));

            return result;
        }

        //ReadFile's trace. Its arguments are formatted only when Debug is on: building them before Trace's own level
        //check cost two string allocations on every read (gh review F25).
        static NtStatus TraceRead(string fileName, IDokanFileInfo info, NtStatus result, int bytesRead, long offset)
        {
            if (!Log.IsEnabled(LogEventLevel.Debug)) return result;
            return Trace(nameof(ReadFile), fileName, info, result, "out " + bytesRead.ToString(), offset.ToString(CultureInfo.InvariantCulture));
        }

        //True when `entry` is the entry at `path` (Dokan's "\folder\file" form): every path segment is compared with
        //the entry's parent chain, leaf first, without allocating. The L11 context guards used to compare only the
        //leaf name, so a context for a same-named file in another folder passed them (gh review F25).
        //An alternate data stream is at "\folder\file:stream" (or ":stream:$DATA"), and "\folder\file::$DATA" is the file.
        static bool IsEntryAtPath(FileSystemEntry entry, string path)
        {
            if (entry.StreamHost is { } host)
            {
                return RootFolder.TrySplitStreamPath(path, out var hostPath, out var streamName)
                    && streamName != null
                    && streamName.Equals(entry.Name, StringComparison.OrdinalIgnoreCase)
                    && IsEntryAtLiteralPath(host, hostPath);
            }

            if (IsEntryAtLiteralPath(entry, path)) return true;
            return path.Contains(':')
                && RootFolder.TrySplitStreamPath(path, out var mainPath, out var mainStream)
                && mainStream == null
                && IsEntryAtLiteralPath(entry, mainPath);
        }

        static bool IsEntryAtLiteralPath(FileSystemEntry entry, string path)
        {
            var remaining = path.AsSpan().TrimEnd('\\');
            for (FileSystemEntry? current = entry; current is not null and not RootFolder; current = current.Parent)
            {
                var separator = remaining.LastIndexOf('\\');
                if (!remaining[(separator + 1)..].Equals(current.Name, StringComparison.OrdinalIgnoreCase)) return false;
                remaining = separator >= 0 ? remaining[..separator] : ReadOnlySpan<char>.Empty;
            }
            return remaining.TrimStart('\\').IsEmpty;   //both reached the root together
        }

        //An entry as Dokan reports one: the tree's own facts (libVFS), in Dokan's structure
        public static FileInformation ToFileInformation(FileSystemEntry entry) => new()
        {
            FileName = entry.Name,
            Attributes = entry.Attributes,
            Length = entry is FileEntry file ? file.Length : 0,
            CreationTime = entry.Created,
            LastAccessTime = entry.Accessed,
            LastWriteTime = entry.Modified,
        };

        const long STATUS_FILE_IS_A_DIRECTORY = 0xC00000BAL;
        const FileOptions FileNonDirectoryFile = (FileOptions)0x40;

        public NtStatus CreateFile(string fileName, FileAccess access, FileShare share, FileMode mode,
            FileOptions options, FileAttributes attributes, IDokanFileInfo info)
        {
            var result = DokanResult.Success;
            var filePath = fileName;

            //L11 defense-in-depth: start every open with a provably-clean context. Forensics
            //(2026-08-08, TEST_ANALYSIS.md "L11 CAUSE") showed contexts never actually arrive at
            //CreateFile - dokany zeroes both its pooled DOKAN_IO_EVENT and DOKAN_OPEN_INFO structs
            //on reuse (dokan_pool.c) - so this is pure insurance. Crucially it must be TryZero and
            //NOT `info.Context = null`: DokanNet's setter calls GCHandle.Free() on whatever number
            //is present, and if that number were stale its slot could since have been recycled to
            //ANOTHER file's live handle - freeing it would detonate that open. Zero-without-free
            //leaks at worst one small object; freeing a foreign live handle corrupts the process.
            if (ContextForensics.Enabled) ContextForensics.OnCreateEntry(info, fileName);
            DokanRawContext.TryZero(info);

            //This volume is read-only. Every disposition that would create or overwrite fails the way it does on
            //read-only media; one that merely opens an existing entry (Open, or OpenOrCreate when it exists) is an
            //open. Create and truncate dispositions used to fall through to Success, hidden only by the driver's
            //write-protect flag (gh review F23).
            if (info.IsDirectory)
            {
                try
                {
                    var entry = Root.GetEntryFromPath(filePath);
                    switch (mode)
                    {
                        case FileMode.Open:
                        case FileMode.OpenOrCreate:
                            if (entry is Folder) break;
                            return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                                entry != null ? DokanResult.NotADirectory                  //a file opened as a directory
                                : mode == FileMode.Open ? DokanResult.PathNotFound
                                : DokanResult.AccessDenied);                               //would create it

                        case FileMode.CreateNew:
                            return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                                entry != null ? DokanResult.FileExists : DokanResult.AccessDenied);

                        default:   //Create, Truncate, Append: would create or overwrite
                            return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                                DokanResult.AccessDenied);
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                        DokanResult.AccessDenied);
                }
            }
            else
            {
                var pathExists = true;
                var pathIsDirectory = false;

                var readWriteAttributes = (access & DataAccess) == 0;
                var readAccess = (access & DataWriteAccess) == 0;

                var fileSystemEntry = Root.GetEntryFromPath(filePath);
                pathExists = fileSystemEntry != null;
                pathIsDirectory = fileSystemEntry is Folder;

                //Without this block, some programs can't enumerate the drive. Eg. log4jscanner.exe
                //See: https://github.com/dokan-dev/dokan-dotnet/issues/274
                if (pathIsDirectory)
                {
                    // Explorer opens directories with GenericRead and expects success.
                    // Previously we treated GenericRead as "NonDirectoryFile", which broke folder copies
                    // (especially for special folders like Users) and caused UAC prompts / failures.
                    if ((options & FileNonDirectoryFile) != 0)
                    {
                        return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                            (NtStatus)STATUS_FILE_IS_A_DIRECTORY);
                    }

                    // CRITICAL: Do NOT return failure here just because access is GenericRead.
                    // Explorer NEEDS GenericRead to copy folders.

                    info.IsDirectory = true;
                }

                switch (mode)
                {
                    case FileMode.Open:
                    case FileMode.OpenOrCreate:   //an existing entry opens exactly as with Open

                        if (pathExists)
                        {
                            // check if driver only wants to read attributes, security info, or open directory
                            if (readWriteAttributes || pathIsDirectory)
                            {
                                if (pathIsDirectory && (access & FileAccess.Delete) == FileAccess.Delete
                                    && (access & FileAccess.Synchronize) != FileAccess.Synchronize)
                                    //It is a DeleteFile request on a directory
                                    return Trace(nameof(CreateFile), fileName, info, access, share, mode, options,
                                        attributes, DokanResult.AccessDenied);

                                info.IsDirectory = pathIsDirectory;
                                // info.Context = new object();
                                // must set it to something if you return DokanError.Success

                                return Trace(nameof(CreateFile), fileName, info, access, share, mode, options,
                                    attributes, DokanResult.Success);
                            }
                        }
                        else
                        {
                            return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                                mode == FileMode.Open ? DokanResult.FileNotFound : DokanResult.AccessDenied);
                        }
                        break;

                    case FileMode.CreateNew:
                        return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                            pathExists ? DokanResult.FileExists : DokanResult.AccessDenied);

                    case FileMode.Truncate:
                        return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                            pathExists ? DokanResult.AccessDenied : DokanResult.FileNotFound);

                    default:   //Create (overwrite or create), Append: would create or overwrite
                        return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                            DokanResult.AccessDenied);
                }

                try
                {
                    if (fileSystemEntry is FileEntry file)
                    {
                        info.Context = file.Open();
                        if (ContextForensics.Enabled) ContextForensics.OnAlloc(info, fileName);
                    }
                }
                catch (UnauthorizedAccessException) // don't have access rights
                {
                    return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                        DokanResult.AccessDenied);
                }
                catch (DirectoryNotFoundException)
                {
                    return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                        DokanResult.PathNotFound);
                }
                catch (Exception ex)
                {
                    //never let an exception escape a Dokan callback - it surfaces to the app as 0x800705AA
                    Log.Error(ex, $"CreateFile failed opening a stream for '{fileName}'.");
                    return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                        DokanResult.Error);
                }
            }
            return Trace(nameof(CreateFile), fileName, info, access, share, mode, options, attributes,
                result);
        }

        //THE L11 CURE (2026-08-08): release the per-handle context at CloseFile ONLY - never at
        //Cleanup. info.Context is a raw GCHandle number, and every in-flight operation on this
        //open carries its own per-event copy of it (dokany copies UserContext into each event at
        //setup - dokan.c, SetupIOEventForProcessing). Freeing at Cleanup - while a killed client's
        //slow reads were still in flight - left those reads holding a dangling number that the
        //runtime recycled to the next CreateFile within milliseconds; their next info.Context
        //access then resolved to ANOTHER file's live stream. That was the entire cross-file bleed
        //mechanism (forensics: TEST_ANALYSIS.md "L11 CAUSE FOUND"). dokany defers the CloseFile
        //callback until OpenCount==0, i.e. until every in-flight event on this open has drained
        //(dokan.c, ReleaseDokanOpenInfo) - so CloseFile is the one point where a free can never
        //strand a live copy in a concurrent operation.
        static void ReleaseContext(IDokanFileInfo info, string fileName)
        {
            if (info.Context is FileHandle handle)
            {
                if (ContextForensics.Enabled) ContextForensics.OnRelease(info, fileName, handle.Entry.Name);

                //Belt-and-braces: if the context names another file (should be impossible now that
                //nothing frees early), neither dispose nor free it - it may be another open's LIVE
                //handle, and DokanNet's setter would GCHandle.Free it. Zero-without-free instead;
                //ReadFile's by-name path correctly serves any straggler operations.
                if (!IsEntryAtPath(handle.Entry, fileName))
                {
                    Log.Warning($"CloseFile context mismatch: '{fileName}' holds a stream for "
                              + $"'{handle.Entry.Name}'. Dropping it without dispose/free.");
                    DokanRawContext.TryZero(info);
                    return;
                }

                //Disposes only a stream the handle owns; shared streams (eg. mounted partition images) live for the
                //lifetime of the VFS. With the release moved to CloseFile, dokany guarantees no ReadFile can still be
                //running on this open (the handle takes its read lock all the same, as pure defence).
                handle.Dispose();

                info.Context = null;   //safe here, and ONLY here: no in-flight op holds a copy
            }
        }

        public void Cleanup(string fileName, IDokanFileInfo info)
        {
#if TRACE
            if (info.Context != null)
                Log.Debug(DokanFormat($"{nameof(Cleanup)}('{fileName}', {info} - entering"));
#endif

            //Deliberately does NOT release the context. Freeing it here was the L11 root cause:
            //Cleanup arrives while in-flight reads still carry copies of the GCHandle number (a
            //killed client's reads outlive its handles), and dokany only guarantees the open is
            //quiescent at CloseFile. See ReleaseContext.

            Trace(nameof(Cleanup), fileName, info, DokanResult.Success);
        }

        public void CloseFile(string fileName, IDokanFileInfo info)
        {
#if TRACE
            if (info.Context != null)
                Log.Debug(DokanFormat($"{nameof(CloseFile)}('{fileName}', {info} - entering"));
#endif

            ReleaseContext(info, fileName);

            Trace(nameof(CloseFile), fileName, info, DokanResult.Success);
        }

        //Dokan abandons an operation that outlives options.TimeOut (surfacing to the app as 0x800705AA,
        //and at the threshold it can unmount the volume). A few reads are genuinely slow, so the shared read
        //watchdog (libVFS's ReadWatchdog, which says when a read is slow and when the mount is stuck) keeps such
        //a read alive by extending its Dokan deadline on each of its ticks.
        //
        //Dokan's per-operation timeout. DokanMountProvider creates the mount with options.TimeOut set from this, and
        //a slow read is extended by the same amount each tick, so one constant keeps the two in step: the watchdog
        //ticks four times within it.
        public const int OperationTimeoutMs = 4 * ReadWatchdog.TickIntervalMs;

        //A read being served, as the watchdog knows it. The IDokanFileInfo's native handle is valid ONLY while its
        //ReadFile callback is on the stack: the watchdog calls KeepAlive only while the read is registered, and
        //ReadFile unregisters it (the `using`) before it returns. See WatchedRead.Completed.
        sealed class DokanRead(IDokanFileInfo info, string fileName, long offset, int length) : WatchedRead(fileName, offset, length)
        {
            protected override void KeepAlive() => info.TryResetTimeout(OperationTimeoutMs);   //push the deadline out by a full timeout
        }

        public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
        {
            //Console.WriteLine($"ReadFile {buffer.Length:N0} bytes: {fileName}");

            bytesRead = 0;

            //extend the Dokan deadline if this read runs long (some fragmented files are genuinely slow).
            //Just registers with the shared watchdog (a dictionary insert/remove); a fast read is gone
            //before the next tick, so the common path pays no Timer alloc.
            using var watchdog = ReadWatchdog.Watch(new DokanRead(info, fileName, offset, buffer.Length));

            // A Dokan callback must never throw: an unhandled exception becomes a generic driver failure
            // that surfaces to the calling app as 0x800705AA (ERROR_NO_SYSTEM_RESOURCES). Return a status.
            try
            {
            //Read the native context exactly ONCE. Every info.Context access dereferences the raw
            //GCHandle stored in this operation's native DOKAN_FILE_INFO; if that value is stale
            //(see the L11 notes below) its target can differ between two reads.
            var contextObj = info.Context;

            if (contextObj == null) // memory mapped read
            {
                var fileSystemEntry = Root.GetEntryFromPath(fileName);
                if (fileSystemEntry is FileEntry file)
                {
                    //paging reads have no handle context; FileEntry keeps one reusable stream for them
                    //instead of opening (and disposing) one per page fault
                    bytesRead = file.ReadWithoutHandle(buffer, offset, buffer.Length);
                }
                else
                {
                    return Trace(nameof(ReadFile), fileName, info, DokanResult.FileNotFound);
                }
            }
            else // normal read
            {
                if (contextObj is not FileHandle handle)
                {
                    if (ContextForensics.Enabled) ContextForensics.OnNonStream(info, fileName, contextObj.GetType().FullName ?? "?");
                    return Trace(nameof(ReadFile), fileName, info, DokanResult.Unsuccessful);
                }


                //FIX (L11, part 2 of 2): refuse to serve a context that belongs to another file.
                //Part 1 stops a stale context leaking through CreateFile, but it cannot help if the
                //driver hands back a recycled context WITHOUT a fresh CreateFile - which is exactly
                //what the diagnostic caught ("same handle instance first served A, now
                //asked for B"). So the read path itself must not trust the context: verify it names
                //the file being requested, and if it does not, serve the file by NAME instead.
                //That turns what was silent cross-file corruption into a correct (marginally
                //slower) read, which is the right trade in a filesystem.
                if (!IsEntryAtPath(handle.Entry, fileName))
                {
                    if (ContextForensics.Enabled) ContextForensics.OnForeignRead(info, fileName, handle.Entry.Name);
                    Log.Warning($"ReadFile context mismatch: '{fileName}' was handed a stream for "
                              + $"'{handle.Entry.Name}'. Serving by name instead.");

                    //Self-heal the open: zero this event's copy WITHOUT freeing (the number may be
                    //another open's live handle). When this op completes, dokany writes the 0 back
                    //to the shared UserContext, so subsequent ops on this open take the (correct)
                    //by-name path instead of re-dereferencing the poisoned number - and DokanNet's
                    //CloseFileProxy finally-block no longer double-frees it at close.
                    DokanRawContext.TryZero(info);

                    if (Root.GetEntryFromPath(fileName) is FileEntry byName)
                    {
                        bytesRead = byName.ReadWithoutHandle(buffer, offset, buffer.Length);
                        return TraceRead(fileName, info, DokanResult.Success, bytesRead, offset);
                    }
                    return Trace(nameof(ReadFile), fileName, info, DokanResult.FileNotFound);
                }

                //Bounded by the file's end, read in full, and serialised as the file's streams need: see
                //FileHandle.Read, which every mount provider reads through. (It used to call ReadAtLeast(buffer,
                //toRead), which reads into the WHOLE buffer, so a stream longer than its entry would have served
                //bytes past the file's end - gh review F12.)
                bytesRead = handle.Read(offset, buffer, 0, buffer.Length);
            }
            return TraceRead(fileName, info, DokanResult.Success, bytesRead, offset);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"ReadFile failed for '{fileName}' at offset {offset}.");
                bytesRead = 0;
                return Trace(nameof(ReadFile), fileName, info, DokanResult.Error,
                    offset.ToString(CultureInfo.InvariantCulture));
            }
        }

        public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
        {
            bytesWritten = 0;

            return Trace(nameof(WriteFile), fileName, info, DokanResult.NotImplemented, "out " + bytesWritten.ToString(),
                offset.ToString(CultureInfo.InvariantCulture));
        }

        //A read-only volume has nothing to flush. Flushing the backing streams could also throw
        //NotImplementedException (CachingStream, SubStream), which escaped the old IOException catch (gh review F21).
        public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
            => Trace(nameof(FlushFileBuffers), fileName, info, DokanResult.Success);

        public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
        {
            //Console.WriteLine($"GetFileInformation: {fileName}");

            // may be called with info.Context == null, but usually it isn't

            fileInfo = default;

            var fileSystemEntry = Root.GetEntryFromPath(fileName);
            if (fileSystemEntry == null)
            {
                return Trace(nameof(GetFileInformation), fileName, info, DokanResult.FileNotFound);
            }

            fileInfo = ToFileInformation(fileSystemEntry);

            return Trace(nameof(GetFileInformation), fileName, info, DokanResult.Success);
        }

        public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info)
        {
            // This function is not called because FindFilesWithPattern is implemented
            // Return DokanResult.NotImplemented in FindFilesWithPattern to make FindFiles called
            try
            {
                files = FindFilesHelper(fileName, "*");
                return Trace(nameof(FindFiles), fileName, info, DokanResult.Success);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"FindFiles failed for '{fileName}'.");
                files = Array.Empty<FileInformation>();
                return Trace(nameof(FindFiles), fileName, info, DokanResult.Error);
            }
        }

        public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info)
        {
            //this is a read-only virtual file system; attributes cannot be changed
            return Trace(nameof(SetFileAttributes), fileName, info, DokanResult.NotImplemented, attributes.ToString());
        }

        public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime, DateTime? lastWriteTime, IDokanFileInfo info)
        {
            return Trace(nameof(SetFileTime), fileName, info, DokanResult.NotImplemented, creationTime, lastAccessTime, lastWriteTime);
        }

        public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
        {
            //this is a read-only virtual file system
            return Trace(nameof(DeleteFile), fileName, info, DokanResult.AccessDenied);
        }

        public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
        {
            //this is a read-only virtual file system
            return Trace(nameof(DeleteDirectory), fileName, info, DokanResult.AccessDenied);
        }

        public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
        {
            return Trace(nameof(MoveFile), oldName, info, DokanResult.NotImplemented, newName,
                replace.ToString(CultureInfo.InvariantCulture));
        }

        public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info)
        {
            return NtStatus.NotImplemented;
        }

        public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info)
        {
            return NtStatus.NotImplemented;
        }

        public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info)
        {
            return DokanResult.NotImplemented;
        }

        public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info)
        {
            return DokanResult.NotImplemented;
        }

        public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes, out long totalNumberOfFreeBytes, IDokanFileInfo info)
        {
            //this gets called often; the tree keeps the sum for a few seconds
            var totalInUse = Root.GetTotalFileBytes();

            totalNumberOfBytes = totalInUse * 10;

            totalNumberOfFreeBytes = totalNumberOfBytes - totalInUse;
            freeBytesAvailable = totalNumberOfFreeBytes;

            return Trace(nameof(GetDiskFreeSpace), null, info, DokanResult.Success, "out " + freeBytesAvailable.ToString(),
                "out " + totalNumberOfBytes.ToString(), "out " + totalNumberOfFreeBytes.ToString());
        }

        public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features,
            out string fileSystemName, out uint maximumComponentLength, IDokanFileInfo info)
        {
            volumeLabel = VolumeLabel;
            fileSystemName = "clonezilla-util";
            maximumComponentLength = 256;

            //note: no CaseSensitiveSearch, because path lookups are case-insensitive. NamedStreams: NTFS alternate data
            //streams are served as streams (FindStreams; DokanMountProvider mounts with DokanOptions.AltStream).
            features = FileSystemFeatures.CasePreservedNames |
                        FileSystemFeatures.UnicodeOnDisk |
                        FileSystemFeatures.NamedStreams |
                        FileSystemFeatures.ReadOnlyVolume;

            return Trace(nameof(GetVolumeInformation), null, info, DokanResult.Success, "out " + volumeLabel,
                "out " + features.ToString(), "out " + fileSystemName);
        }

        public NtStatus GetFileSecurity(string fileName, out FileSystemSecurity? security, AccessControlSections sections,
                            IDokanFileInfo info)
        {
            security = null;
            return DokanResult.NotImplemented;
        }

        public NtStatus SetFileSecurity(string fileName, FileSystemSecurity security, AccessControlSections sections,
            IDokanFileInfo info)
        {
            return DokanResult.NotImplemented;
        }

        public NtStatus Mounted(string mountPoint, IDokanFileInfo info)
        {
            return Trace(nameof(Mounted), null, info, DokanResult.Success);
        }

        public NtStatus Unmounted(IDokanFileInfo info)
        {
            return Trace(nameof(Unmounted), null, info, DokanResult.Success);
        }

        //DokanNet 2.3.0.3 crashes the process on any stream this returns, so while it's the DokanNet in use, streams are
        //listed by DokanFindStreamsFix's own callback (which calls ListStreams) and this answers NotImplemented: reached
        //only if that fix couldn't be installed, or in the moment between mounting and installing it.
        public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
        {
            streams = Array.Empty<FileInformation>();
            if (DokanFindStreamsFix.DokanNetIsBroken) return Trace(nameof(FindStreams), fileName, info, DokanResult.NotImplemented);

            var status = ListStreams(fileName, out var list);
            if (status == DokanResult.Success) streams = list.Select(stream => new FileInformation { FileName = stream.Name, Length = stream.Length }).ToList();
            return Trace(nameof(FindStreams), fileName, info, status);
        }

        /// <summary>
        /// A file's or folder's streams as NTFS lists them (FindFirstStreamW: dir /r, Get-Item -Stream *); see
        /// <see cref="FileSystemEntry.ListStreams"/>.
        /// </summary>
        public NtStatus ListStreams(string fileName, out List<(string Name, long Length)> streams)
        {
            streams = [];
            try
            {
                var entry = Root.GetEntryFromPath(fileName);
                if (entry == null) return DokanResult.FileNotFound;

                streams = entry.ListStreams();
                return DokanResult.Success;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"Listing the streams of '{fileName}' failed.");
                streams = [];
                return DokanResult.Error;
            }
        }

        public IList<FileInformation> FindFilesHelper(string fileName, string searchPattern)
        {
            var fileSystemEntry = Root.GetEntryFromPath(fileName);

            var result = new List<FileInformation>();

            if (fileSystemEntry is Folder folder)
            {
                //Filter the folder's children by the driver's search pattern. DokanNet's own matcher
                //implements the exact Win32/NT wildcard semantics the driver hands us here, including the
                //DOS wildcards the kernel substitutes for the '?', '*.' and '.?' forms ('<', '"', '>').
                //The old in-house regex converter rejected those three characters outright, and the
                //callback then returned an EMPTY directory listing for any such pattern (gh review F6).
                IEnumerable<FileSystemEntry> children = folder.Children;
                if (searchPattern != "*")
                {
                    children = children.Where(child => DokanHelper.DokanIsNameInExpression(searchPattern, child.Name, ignoreCase: true));
                }

                result = children
                            .Where(child => child is not UnlistedFolder)
                            .Select(ToFileInformation)
                            .ToList();
            }
            else if (fileSystemEntry is FileEntry file)
            {
                result.Add(ToFileInformation(file));
            }

            return result;
        }

        public NtStatus FindFilesWithPattern(string fileName, string searchPattern, out IList<FileInformation> files,
            IDokanFileInfo info)
        {
            try
            {
                files = FindFilesHelper(fileName, searchPattern);
                return Trace(nameof(FindFilesWithPattern), fileName, info, DokanResult.Success);
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"FindFilesWithPattern failed for '{fileName}' (pattern '{searchPattern}').");
                files = Array.Empty<FileInformation>();
                return Trace(nameof(FindFilesWithPattern), fileName, info, DokanResult.Error);
            }
        }
    }
}