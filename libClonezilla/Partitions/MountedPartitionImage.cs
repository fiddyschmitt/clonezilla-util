using clonezilla_util.VFS;
using lib7Zip;
using lib7Zip.Native;
using libClonezilla.Cache;
using libClonezilla.Extractors;
using libClonezilla.PartitionContainers;
using libClonezilla.VFS;
using libCommon;
using libCommon.Streams;
using libCommon.Streams.VirtualDisks;
using libDokan.VFS;
using libDokan.VFS.Files;
using libDokan.VFS.Folders;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace libClonezilla.Partitions
{
    public class MountedPartitionImage
    {
        public MountedPartitionImage(Partition partition, Folder partitionFolder, Lazy<IVFS> vfs, DesiredContent desiredContent)
        {
            Partition = partition;
            var imageFilename = $"{partition.PartitionName}.img";

            if (partition.FullPartitionImage == null) throw new Exception($"Cannot mount partition. {nameof(partition.FullPartitionImage)} has not been intialised.");

            Folder imagesFolder;
            if (desiredContent == DesiredContent.ImageFiles)
            {
                imagesFolder = partitionFolder;
            }
            else
            {
                imagesFolder = vfs.Value.CreateTempFolder();
            }

            //the readers' view of the image (an NTFS volume 7-Zip will open - gh #79), the same one the native workers read
            ImageFileEntry = new StreamBackedFileEntry(imageFilename, imagesFolder, partition.ImageForReaders!)
            {
                Created = DateTime.Now,
                Accessed = DateTime.Now,
                Modified = DateTime.Now
            };

            if (desiredContent == DesiredContent.ImageFiles)
            {
                (VhdxFileEntry, VhdxIsForBitLocker) = CreateVhdxFileEntry(partition, imagesFolder);
            }

            if (desiredContent == DesiredContent.Files)
            {
                var tree = GetTree(partitionFolder);
                partitionFolder.AddChildren(tree);
            }
        }

        public enum DesiredContent
        {
            ImageFiles,
            Files
        }

        public Partition Partition { get; }

        public FileEntry ImageFileEntry { get; }

        /// <summary>For a BitLocker partition served by mount-as-image-files (or any partition, with
        /// <see cref="VhdxForEveryPartition"/>): the partition as a .vhdx disk. Null otherwise.</summary>
        public FileEntry? VhdxFileEntry { get; }

        /// <summary>Whether <see cref="VhdxFileEntry"/> is served because the partition is encrypted with BitLocker.</summary>
        public bool VhdxIsForBitLocker { get; }

        /// <summary>
        /// A diagnostic (mount-as-image-files --vhdx-all): serve every partition as a .vhdx too, so Windows can attach it
        /// and read its files with its own drivers, to compare with what the mount serves. Set before partitions mount.
        /// </summary>
        public static bool VhdxForEveryPartition { get; set; }

        //7-Zip can't open a BitLocker volume, but Windows can once the partition is a disk it can attach: the .img's bytes
        //on a GPT disk (see GptPartitionDisk), in a VHDX. Windows then shows the volume locked and offers to unlock it.
        //Read-only, like everything served. Telling BitLocker apart reads the partition's first sector; by now the
        //partition's index is built, so that costs one cached span. (FixedVhd can wrap the same disk as a .vhd, up to
        //2040 GiB; only the .vhdx is served.)
        static (FileEntry? Entry, bool BitLocker) CreateVhdxFileEntry(Partition partition, Folder folder)
        {
            var name = $"[{partition.Container.ContainerName}] [{partition.PartitionName}]";

            //the readers' view is positional whatever the source, so these reads go through the same gate as the .img's
            if (partition.ImageForReaders is not IPositionalReader image) return (null, false);

            bool bitLocker;
            try
            {
                bitLocker = BitLockerVolume.IsVolume(image);
            }
            catch (Exception ex)
            {
                Log.Warning($"{name} Could not read the partition's first sector to tell whether it is encrypted with BitLocker ({ex.Message}); serving it as an image only.");
                return (null, false);
            }
            if (!bitLocker && !VhdxForEveryPartition) return (null, false);

            var identity = $"{partition.Container.ContainerName}\\{partition.PartitionName}";
            var disk = new GptPartitionDisk(image, identity, partition.PartitionName);
            if (!FixedVhdx.Fits(disk.Length))
            {
                var what = bitLocker ? "The partition is encrypted with BitLocker, but at" : "At";
                Log.Warning($"{name} {what} {image.Length.BytesToString()} the partition is larger than a VHDX can hold (64 TiB), so it is served as an image only.");
                return (null, false);
            }

            var vhdxFilename = $"{partition.PartitionName}.vhdx";
            Log.Information(bitLocker
                ? $"{name} The partition is encrypted with BitLocker, which 7-Zip can't open. Serving it as {vhdxFilename} too, for Windows to attach and unlock."
                : $"{name} Serving it as {vhdxFilename} too (--vhdx-all), for Windows to attach and read with its own drivers.");
            var entry = new StreamBackedFileEntry(vhdxFilename, folder, new PositionalCursorStream(FixedVhdx.Create(disk, identity)))
            {
                Created = DateTime.Now,
                Accessed = DateTime.Now,
                Modified = DateTime.Now,
                ReadOnly = true
            };
            return (entry, bitLocker);
        }

        //partitionFolder: the folder serving the partition's root, which holds any streams of the root folder itself
        public List<FileSystemEntry> GetTree(Folder partitionFolder)
        {
            var container = Partition.Container;
            var partitionName = Partition.PartitionName;

            Log.Information($"[{container.ContainerName}] [{partitionName}] Retrieving a list of files.");

            // Feed the native engine the partition's in-process decompressed stream directly (NOT the
            // Dokan path) - reading our own mount in-process risks a Dokan callback-thread deadlock. Each
            // native 7z worker gets its own independent cursor over it (lock-free on the compressed serving
            // path, so the workers decode in parallel - see Partition.CreateReaderFactory).
            var partitionStreamFactory = Partition.CreateReaderFactory();

            IExtractor extractor;
            List<ArchiveEntry> filesInArchive;

            try
            {
                // Building the extractor opens (and pre-warms) the partition - one unreadable partition
                // must not bring down the whole mount, so this is inside the try.
                extractor = DetermineExtractor.FindExtractor(partitionStreamFactory);

                if (extractor is IFileListProvider fileListProvider)
                {
                    filesInArchive = UnavailableEntries.Exclude(Partition.GetFilesInPartition(fileListProvider).ToList(), $"[{container.ContainerName}] [{partitionName}]");

                    //S4: no Stream.Synchronized wrapper here. Every consumer of these streams already
                    //serialises: DokanVFS.ReadFile locks the per-handle stream's ReadLock (each handle
                    //owns its own stream - CreatesNewStreamPerCall), ReadForMemoryMap keeps a dedicated
                    //stream under its own lock, and ReleaseContext disposes under the same handle lock.
                    //The wrapper only added a lock acquisition to every read (L12 lock inventory, #2).
                }
                else
                {
                    Log.Error($"[{container.ContainerName}] [{partitionName}] Could not find a suitable extractor for this partition. Returning empty file list.");
                    filesInArchive = [];
                }
            }
            catch (NotAnArchiveException)
            {
                //expected: this partition has no filesystem 7-Zip can browse (e.g. a raw bios_grub partition). Serve it as empty.
                Log.Information($"[{container.ContainerName}] [{partitionName}] No browsable filesystem found in this partition. Serving it with no files.");
                return [];
            }
            catch (DllNotFoundException ex)
            {
                //The native 7-Zip engine (lib7zNative.dll) failed to LOAD. That is global, not a property
                //of this partition - EVERY partition would be empty - so surface it clearly and fatally
                //rather than silently serving an empty drive after a long index build (gh #89). The
                //historical cause was lib7zNative depending on the VC++ runtime (VCRUNTIME140.dll); the
                //shipped DLL is now statically linked (build.ps1 /MT), so this guards future regressions.
                Log.Fatal(ex, $"The native 7-Zip engine (lib7zNative.dll) could not be loaded, so file "
                            + $"contents cannot be read. This is not specific to [{partitionName}] - it affects the whole mount. "
                            + $"If you built clonezilla-util yourself, build lib7zNative with the static CRT (/MT); "
                            + $"otherwise please report this at https://github.com/fiddyschmitt/clonezilla-util/issues with your Windows version.");
                throw;
            }
            catch (Exception ex)
            {
                Log.Error(ex, $"[{container.ContainerName}] [{partitionName}] Error while getting files in partition. Returning empty file list.");
                return [];
            }

            var streamCount = filesInArchive.Count(entry => entry.IsAltStream);
            var streamsNote = streamCount > 0 ? $", and {streamCount:N0} alternate data stream(s)" : "";
            var wofCounts = filesInArchive
                                .Where(entry => entry.Wof != null)
                                .GroupBy(entry => entry.Wof!.Value)
                                .OrderBy(group => group.Key)
                                .Select(group => $"{group.Count():N0} {group.Key}")
                                .ToList();
            var wofNote = wofCounts.Count > 0 ? $" (WOF-compressed, served decompressed: {string.Join(", ", wofCounts)})" : "";
            Log.Information($"[{container.ContainerName}] [{partitionName}] Contains {filesInArchive.Count - streamCount:N0} files{wofNote}{streamsNote}.");

            Log.Information($"[{container.ContainerName}] [{partitionName}] Creating file system tree.");
            var tree = CreateTree(container.ContainerName, partitionName, filesInArchive, extractor, partitionFolder);

            return tree;
        }

        protected static List<FileSystemEntry> CreateTree(string containerName, string partitionName, List<ArchiveEntry> allEntries, IExtractor extractor, Folder partitionRoot)
        {
            Log.Debug($"[{containerName}] [{partitionName}] Building folder dictionary.");
            var entries = allEntries
                                .Where(archiveEntry => !archiveEntry.IsAltStream)   //streams hang off their host (AttachAlternateStreams), not a folder
                                .Select(archiveEntry =>
                                {
                                    FileSystemEntry newEntry;

                                    string containingFolder;
                                    string pathInArchive;
                                    if (archiveEntry.IsFolder)
                                    {
                                        var virtualFolderPath = archiveEntry.Path;
                                        if (virtualFolderPath.EndsWith(@"\."))
                                        {
                                            //trim only the trailing "\." - a blanket Replace would corrupt dot-folders elsewhere in the path (eg. home\.config\.)
                                            virtualFolderPath = virtualFolderPath[..^2];
                                        }

                                        var name = ArchivePath.GetFileName(virtualFolderPath);
                                        newEntry = new Folder(name, null)
                                        {
                                            Created = archiveEntry.Created,
                                            Modified = archiveEntry.Modified,
                                            Accessed = archiveEntry.Accessed,
                                        };

                                        containingFolder = ArchivePath.GetDirectoryName(virtualFolderPath);
                                        pathInArchive = virtualFolderPath;
                                    }
                                    else
                                    {
                                        var virtualFilePath = archiveEntry.Path;

                                        newEntry = new SevenZipBackedFileEntry(archiveEntry, null, extractor);

                                        containingFolder = ArchivePath.GetDirectoryName(virtualFilePath);
                                        pathInArchive = virtualFilePath;
                                    }

                                    return new
                                    {
                                        NewEntry = newEntry,
                                        ContainingFolder = containingFolder,
                                        PathInArchive = pathInArchive
                                    };
                                })
                                .GroupBy(
                                    entry => entry.PathInArchive,
                                    entry => entry,
                                    (key, grp) => grp.First()
                                )
                                .ToList();

            var folderLookup = entries
                                .Where(entry => entry.NewEntry is Folder)
                                .ToDictionary(
                                    entry => entry.PathInArchive,
                                    entry => entry.NewEntry as Folder);

            var pathLookup = entries
                                .ToDictionary(
                                    vfsEntry => vfsEntry.NewEntry,
                                    vfsEntry => vfsEntry.ContainingFolder);

            folderLookup.Add("", null);

            //A folder the listing never mentions (a handler may list only files) is synthesised, with any missing
            //ancestors, so its children keep their place. They used to be promoted to the partition root under their
            //leaf names (gh review F27).
            var synthesisedFolders = new List<Folder>();
            Folder? GetOrCreateFolder(string folderPath)
            {
                if (folderLookup.TryGetValue(folderPath, out var existing)) return existing;

                var folder = new Folder(ArchivePath.GetFileName(folderPath), null);
                folderLookup[folderPath] = folder;
                synthesisedFolders.Add(folder);
                folder.Parent = GetOrCreateFolder(ArchivePath.GetDirectoryName(folderPath));
                return folder;
            }

            Log.Debug($"[{containerName}] [{partitionName}] Establishing parent/child relationships.");
            entries
                .Select(entry => entry.NewEntry)
                .Cast<FileSystemEntry>()
                .ForEach(fileSystemEntry =>
                {
                    fileSystemEntry.Parent = GetOrCreateFolder(pathLookup[fileSystemEntry]);
                });

            if (synthesisedFolders.Count > 0)
            {
                Log.Information($"[{containerName}] [{partitionName}] {synthesisedFolders.Count:N0} folder(s) were missing from the listing; created them so their contents keep their paths.");
            }

            //Attached while the tree is still unreachable from the mount (the caller adds it to the partition folder next),
            //except a stream of the root folder itself, which goes on the live partition folder (copy-on-write, so that's safe).
            var entriesByPath = entries.ToDictionary(entry => entry.PathInArchive, entry => entry.NewEntry, StringComparer.Ordinal);
            AttachAlternateStreams(containerName, partitionName, allEntries, extractor, hostPath =>
                hostPath.Length == 0 ? partitionRoot
                : entriesByPath.TryGetValue(hostPath, out var host) ? host
                : folderLookup.GetValueOrDefault(hostPath));

            var tree = entries
                            .Select(entry => entry.NewEntry)
                            .Cast<FileSystemEntry>()
                            .Concat(synthesisedFolders)
                            .Where(entry => entry.Parent == null)
                            .ToList();

            return tree;
        }

        //Each alternate data stream (NTFS "file:stream") is served as a stream of its file or folder, the way Windows serves
        //one: absent from folder listings, listed by FindStreams (dir /r), opened as "file:stream". It used to be listed as
        //a file named "file:stream", which no program could open (Dokan rejects ':' unless streams are on) and which made
        //.NET folder enumeration throw.
        static void AttachAlternateStreams(string containerName, string partitionName, List<ArchiveEntry> allEntries, IExtractor extractor, Func<string, FileSystemEntry?> findHost)
        {
            var orphaned = 0;
            foreach (var archiveEntry in allEntries)
            {
                if (!archiveEntry.IsAltStream) continue;

                var (hostPath, streamName) = ArchiveEntry.SplitAltStreamPath(archiveEntry.Path);
                var host = findHost(hostPath);
                if (host == null)
                {
                    orphaned++;
                    continue;
                }

                host.AddAlternateStream(new SevenZipBackedFileEntry(archiveEntry, null, extractor) { Name = streamName, Unlisted = archiveEntry.Unlisted });
            }

            if (orphaned > 0)
            {
                Log.Information($"[{containerName}] [{partitionName}] {orphaned:N0} alternate data stream(s) belong to a file or folder the listing doesn't include; they are left out.");
            }
        }
    }
}
