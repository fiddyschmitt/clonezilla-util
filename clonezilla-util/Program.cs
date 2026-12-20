using clonezilla_util.CL.Verbs;
using CommandLine;
using lib7Zip;
using lib7Zip.Native;
using libClonezilla.Cache;
using libClonezilla.Extractors;
using libClonezilla.PartitionContainers;
using libClonezilla.VFS;
using libCommon;
using libCommon.Logging;
using libCommon.Memory;
using libCommon.Streams;
using libDokan;
using libPartclone;
using libSmbMount;
using libVFS.Mounting;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Filters;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using static libClonezilla.Partitions.MountedPartitionImage;

namespace clonezilla_util
{
    public class Program
    {
        const string PROGRAM_NAME = "clonezilla-util";

        //Version has ONE source of truth: <Version> in clonezilla-util.csproj. Read it back from the
        //assembly here so the startup banner and CommandLineParser's --help header can never disagree.
        static readonly string PROGRAM_VERSION =
            Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
            ?? "unknown";

        // Runtime-adjustable log level. Default Information: the mount hot paths then never format or
        // emit the per-operation Debug traces, whose WriteTo.Debug (OutputDebugString) sink and its
        // global lock cost ~22% of thread-time under load (TEST_ANALYSIS.md Lead L12). --verbose flips
        // this to Debug once the verb is parsed, restoring the old firehose for troubleshooting.
        static readonly LoggingLevelSwitch LogLevelSwitch = new(LogEventLevel.Information);

        private enum ReturnCode
        {
            Success = 0,
            InvalidArguments = 1,
            GeneralException = 2,
            PartialFailure = 3,   //the verb ran, but some items could not be processed (e.g. extract skipped files)
            MountProviderUnavailable = 4,   //the mount provider cannot serve here: the Dokan driver is not installed
            MountFailed = 5,      //e.g. the mount point is taken by another volume
        }

        // Anchored to the real executable's folder (not AppContext.BaseDirectory): with
        // IncludeAllContentForSelfExtract the bundle self-extracts to a temp dir and BaseDirectory
        // points there, which would otherwise put the cache in %TEMP% instead of beside the exe.
        // (Tool lookups via Utility.Absolutify intentionally still use BaseDirectory, so they
        // resolve to the extracted ext\ folder.)
        static string CacheFolder = Path.Combine(GetExeDirectory(), "cache");

        static string GetExeDirectory()
        {
            // Environment.ProcessPath is the real on-disk executable and stays put even when a
            // single-file bundle self-extracts its content. Fall back to AppContext.BaseDirectory
            // when launched via the dotnet muxer (e.g. `dotnet clonezilla-util.dll`), where
            // ProcessPath is dotnet itself.
            var processPath = Environment.ProcessPath;
            if (processPath != null &&
                !string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return Path.GetDirectoryName(processPath) ?? AppContext.BaseDirectory;
            }
            return AppContext.BaseDirectory;
        }

        //The log goes beside the exe, like the cache, so it's in one place whatever folder the exe is run from. It used to go
        //to "logs\" under the current folder, which left a logs folder wherever the exe was run. Where the exe's folder
        //can't be written (e.g. under Program Files), it goes to %LOCALAPPDATA%\clonezilla-util\logs instead.
        static string GetLogFolder()
        {
            var besideExe = Path.Combine(GetExeDirectory(), "logs");
            if (CanWriteTo(besideExe)) return besideExe;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "clonezilla-util", "logs");
        }

        static bool CanWriteTo(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                var probe = Path.Combine(folder, $"write-test-{Environment.ProcessId}.tmp");
                File.WriteAllBytes(probe, []);
                File.Delete(probe);
                return true;
            }
            catch
            {
                return false;
            }
        }

        //To get the binary to work when using 'Trim unused code', had to add the TrimMode:
        //  <PublishTrimmed>true</PublishTrimmed>
        //  <TrimMode>partial</TrimMode>

        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ExtractFiles))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ExtractPartitionImage))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(ListContents))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(MountAsFiles))]
        [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(MountAsImageFiles))]
        public static int Main(string[] args)
        {
            //stdout in UTF-8 so `list` prints non-ASCII file names correctly when redirected (the Windows
            //default is the OEM code page, which renders them as '?') (gh review F47). BOM-less, so a
            //redirected `list > files.txt` has no 3-byte prefix on its first record. Guarded: the setter
            //can throw when there is no real console attached.
            try { System.Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false); } catch { }

            //Telemetry for the test analyses (the memory governor's MEM lines) is written only when the test
            //harness asks for it; a user sees none of it, on the console or in the log file.
            TelemetryLog.Enabled = Environment.GetEnvironmentVariable(TelemetryLog.EnvironmentVariable) == "1";

            Log.Logger = new LoggerConfiguration()
                            .MinimumLevel.ControlledBy(LogLevelSwitch)
                            .Filter.With(new SuppressConsecutiveDuplicateFilter())
                            //All log output goes to stderr (standardErrorFromLevel at the lowest level) so
                            //that `list` can write clean, machine-readable records to stdout - a redirected
                            //`list > files.txt` must hold only the file identities, never the banner or the
                            //progress lines (gh review F47). Telemetry, when enabled, goes to the file only.
                            .WriteTo.Logger(console => console
                                .Filter.ByExcluding(Matching.WithProperty<bool>(TelemetryLog.Property, telemetry => telemetry))
                                .Filter.ByExcluding(Matching.WithProperty<bool>(LogFileOnly.Property, fileOnly => fileOnly))
                                //(the lock is shared with ConsoleNotice, whose coloured lines must not run into these)
                                .WriteTo.Console(restrictedToMinimumLevel: LogEventLevel.Information, standardErrorFromLevel: LogEventLevel.Verbose, syncRoot: ConsoleNotice.ConsoleLock))
                            .WriteTo.Debug(restrictedToMinimumLevel: LogEventLevel.Debug)
                            .WriteTo.File(Path.Combine(GetLogFolder(), "clonezilla-util-.log"), rollingInterval: RollingInterval.Day, restrictedToMinimumLevel: LogEventLevel.Information)
                            .CreateLogger();

            //A crash on a worker thread still ends the process, but now it is logged first (gh review F56).
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Log.Fatal(e.ExceptionObject as Exception, "Unhandled exception; the process is terminating.");
                Log.CloseAndFlush();
            };

            Log.Debug("Start");
            PrintProgramVersion();

            var types = LoadVerbs();

            ReturnCode returnCode;
            try
            {
                returnCode = Parser.Default.ParseArguments(args, types)
                                .MapResult(
                                    obj => Run(obj),
                                    HandleErrors);
            }
            catch (libClonezilla.FatalException ex)
            {
                //an expected way for a run to end (thrown by library code instead of Environment.Exit - gh review F56)
                Log.Fatal(ex.Message);
                returnCode = ex.Reason switch
                {
                    libClonezilla.FatalReason.MountProviderUnavailable => ReturnCode.MountProviderUnavailable,
                    libClonezilla.FatalReason.MountFailed => ReturnCode.MountFailed,
                    _ => ReturnCode.InvalidArguments,
                };
            }
            catch (Exception ex)
            {
                Log.Fatal(ex, "Unhandled exception");
                returnCode = ReturnCode.GeneralException;
            }

            Log.Debug($"Exiting with code {(int)returnCode} ({returnCode})");
            return (int)returnCode;
        }

        static void PrintProgramVersion()
        {
            string fullProgramName = $"{PROGRAM_NAME} v{PROGRAM_VERSION}";
            Log.Information(fullProgramName);
        }

        //load all types using Reflection
        private static Type[] LoadVerbs()
        {
            return Assembly.GetExecutingAssembly().GetTypes()
                .Where(t => t.GetCustomAttribute<VerbAttribute>() != null).ToArray();
        }

        private static ReturnCode Run(object obj)
        {
            if (obj is BaseVerb baseVerb)
            {
                if (baseVerb.Verbose)
                {
                    LogLevelSwitch.MinimumLevel = LogEventLevel.Debug;
                    Log.Debug("Verbose logging enabled.");
                }

                if (baseVerb.TempFolder != null)
                {
                    Log.Warning("--temp-folder is ignored: clonezilla-util keeps decoded data in memory and writes no temporary files.");
                }

                if (baseVerb.CacheFolder != null)
                {
                    CacheFolder = baseVerb.CacheFolder;
                }
            }

            //Memory governor: the decoded-span cache grows to fill RAM down to a reserve (not a fixed
            //fraction of total RAM). Resolve reserve/cap CLI > env > default, before any cache is built.
            var verb = obj as BaseVerb;
            long? reserveMb = verb?.MemoryReserveMb;
            string reserveSource = reserveMb != null ? "--memory-reserve" : "default (8% RAM)";
            if (reserveMb == null && long.TryParse(Environment.GetEnvironmentVariable("CLONEZILLA_MEMORY_RESERVE_MB"), out var envReserveMb) && envReserveMb > 0)
            {
                reserveMb = envReserveMb;
                reserveSource = "CLONEZILLA_MEMORY_RESERVE_MB";
            }
            long? cacheMaxMb = verb?.CacheMaxMb;
            if (cacheMaxMb == null && long.TryParse(Environment.GetEnvironmentVariable("CLONEZILLA_CACHE_MAX_MB"), out var envCacheMaxMb) && envCacheMaxMb > 0)
            {
                cacheMaxMb = envCacheMaxMb;
            }
            MemoryGovernor.Configure(reserveMb, cacheMaxMb, reserveSource);

            WholeFileCacheManager.Initialize(CacheFolder);

            switch (obj)
            {
                case ListContents listContentsOptions:

                    ListContents(listContentsOptions);
                    return ReturnCode.Success;

                case MountAsImageFiles mountAsImageOptions:

                    return MountAsImageFiles(mountAsImageOptions);

                case MountAsFiles mountAtFilesOptions:

                    return MountAsFiles(mountAtFilesOptions);

                case ExtractPartitionImage extractPartitionImageOptions:

                    ExtractPartitionImage(extractPartitionImageOptions);
                    return ReturnCode.Success;

                case ExtractFiles extractFilesOptions:

                    return ExtractFiles(extractFilesOptions);
            }

            return ReturnCode.Success;
        }

        private static void ListContents(ListContents listContentsOptions)
        {
            if (listContentsOptions.InputPaths == null) throw new Exception($"{nameof(listContentsOptions.InputPaths)} not specified.");

            //The listing reads each partition's image stream in-process and never mounts anything, for any input:
            //no drive letter, no sentinel probe or mount wait, and no Dokan needed. (It used to mount a temp
            //folder it never read - gh review F45 - and compressed image files were decompressed through a temp
            //mount - gh review F46.)
            var containers = PartitionContainer.FromPaths(
                listContentsOptions.InputPaths.ToList(),
                CacheFolder,
                listContentsOptions.PartitionsToInspect.ToList(),
                true,
                listContentsOptions.ProcessTrailingNulls)
                                .OrderBy(container => container.ContainerName)
                                .ToList();

            libClonezilla.Utility.ThrowIfNoPartitions(containers, "list");

            containers
                .ForEach(container =>
                {
                    container.Partitions
                        .ForEach(partition =>
                        {
                            var partitionName = partition.PartitionName;

                            Log.Information($"[{container.ContainerName}] [{partitionName}] Retrieving a list of files.");

                            // With a warm cache, listing needs no extractor at all: opening the native
                            // 7z workers makes 7z scan the filesystem through the compressed stream,
                            // which cost warm xz listings ~100 s for nothing (TEST_ANALYSIS.md #3).
                            // Only a cache miss constructs one (to enumerate; disposed straight after).
                            IExtractor? extractor = null;
                            try
                            {
                                List<ArchiveEntry> filesInArchive;
                                var cachedList = partition.PartitionCache?.GetFileList();
                                if (cachedList != null)
                                {
                                    filesInArchive = cachedList
                                        .Where(entry => !ArchivePath.GetFileName(entry.Path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                                        .ToList();
                                }
                                else
                                {
                                    // Listing only enumerates - one worker is enough (mounting uses several for
                                    // concurrent reads).
                                    extractor = DetermineExtractor.FindExtractor(
                                        partition.CreateReaderFactory(),
                                        DetermineExtractor.ListingWorkerCount);

                                    if (extractor is IFileListProvider fileListProvider)
                                    {
                                        filesInArchive = partition.GetFilesInPartition(fileListProvider).ToList();
                                    }
                                    else
                                    {
                                        Log.Error($"[{container.ContainerName}] [{partitionName}] Could not find a suitable extractor for this partition. Returning empty file list.");
                                        filesInArchive = [];
                                    }
                                }

                                filesInArchive = UnavailableEntries.Exclude(filesInArchive, $"[{container.ContainerName}] [{partitionName}]");

                                {
                                    foreach (var archiveEntry in filesInArchive)
                                    {
                                        //a stream Windows lists nowhere (the Cloud Files platform's own) isn't listed here either
                                        if (archiveEntry.Unlisted) continue;

                                        var filenameIncludingPartition = ArchivePath.Join(container.ContainerName, partitionName, archiveEntry.Path);

                                        Console.Write(filenameIncludingPartition);
                                        if (listContentsOptions.UseNullSeparator)
                                        {
                                            Console.Write(char.MinValue);
                                        }
                                        else
                                        {
                                            Console.Write(listContentsOptions.OutputSeparator);
                                        }
                                    }
                                }
                            }
                            catch (NotAnArchiveException)
                            {
                                //expected: this partition has no filesystem 7-Zip can browse (e.g. a raw bios_grub partition).
                                Log.Information($"[{container.ContainerName}] [{partitionName}] No browsable filesystem found in this partition. Listing no files.");
                            }
                            finally
                            {
                                (extractor as IDisposable)?.Dispose();
                            }
                        });
                });

            //the records above are the program's real output; make sure they are all on the wire before we
            //exit (stdout is UTF-8 and separate from the stderr log stream) (gh review F47).
            Console.Out.Flush();
        }

        private static ReturnCode MountAsImageFiles(MountAsImageFiles mountAsImageOptions)
        {
            if (mountAsImageOptions.InputPaths == null) throw new Exception($"{nameof(mountAsImageOptions.InputPaths)} not specified.");

            if (!TryCreateVfs(mountAsImageOptions, out var vfs, out var mountError))
            {
                Log.Error(mountError);
                return ReturnCode.InvalidArguments;
            }

            var containers = PartitionContainer.FromPaths(
                mountAsImageOptions.InputPaths.ToList(),
                CacheFolder,
                mountAsImageOptions.PartitionsToMount.ToList(),
                true,
                mountAsImageOptions.ProcessTrailingNulls);

            libClonezilla.Partitions.MountedPartitionImage.VhdxForEveryPartition = mountAsImageOptions.VhdxForEveryPartition;
            var mounted = libClonezilla.Utility.PopulateVFS(vfs, vfs.Value.RootFolder.Value, containers, DesiredContent.ImageFiles);

            var mountedAt = ReportMounted(vfs.Value);

            //Indexing is done by now (each partition built its index as it loaded), so the disks are ready to attach.
            //Printed, not logged: the command is meant to be copied.
            foreach (var partition in mounted.SelectMany(container => container.MountedPartitions).Where(partition => partition.VhdxFileEntry != null))
            {
                var disk = partition.VhdxFileEntry!.FullPath;
                Console.WriteLine();
                Console.WriteLine(partition.VhdxIsForBitLocker
                    ? $"{partition.Partition.PartitionName} is encrypted with BitLocker. To open it, attach it from an elevated PowerShell:"
                    : $"To read {partition.Partition.PartitionName} with Windows' own drivers, attach it from an elevated PowerShell:");
                Console.WriteLine();
                Console.WriteLine($"    Mount-DiskImage -Access ReadOnly -ImagePath \"{disk}\"");
                Console.WriteLine();
                Console.WriteLine(partition.VhdxIsForBitLocker
                    ? $"Windows then shows it as a locked drive: open it and enter the password or recovery key. To detach it: Dismount-DiskImage -ImagePath \"{disk}\""
                    : $"To detach it: Dismount-DiskImage -ImagePath \"{disk}\"");
                if (vfs.Value.Provider is SmbMountProvider)
                {
                    //a connection to a share belongs to the logon session that made it, and an elevated PowerShell is another
                    Console.WriteLine("An elevated PowerShell cannot open a share connected by this window. Mount with Dokan (the default) to attach the disk.");
                }
                Console.WriteLine();
            }

            if (!mountAsImageOptions.NoExplorer && vfs.Value.Provider.MountsLocally) Process.Start("explorer.exe", mountedAt);

            ServeUntilEnter(vfs.Value);
            return ReturnCode.Success;
        }

        private static ReturnCode MountAsFiles(MountAsFiles mountAsFilesOptions)
        {
            if (mountAsFilesOptions.InputPaths == null) throw new Exception($"{nameof(mountAsFilesOptions.InputPaths)} not specified.");

            if (!TryCreateVfs(mountAsFilesOptions, out var vfs, out var mountError))
            {
                Log.Error(mountError);
                return ReturnCode.InvalidArguments;
            }

            var containers = PartitionContainer.FromPaths(
                mountAsFilesOptions.InputPaths.ToList(),
                CacheFolder,
                mountAsFilesOptions.PartitionsToMount.ToList(),
                true,
                mountAsFilesOptions.ProcessTrailingNulls);

            libClonezilla.Utility.PopulateVFS(vfs, vfs.Value.RootFolder.Value, containers, DesiredContent.Files);

            var mountedAt = ReportMounted(vfs.Value);
            if (!mountAsFilesOptions.NoExplorer && vfs.Value.Provider.MountsLocally) Process.Start("explorer.exe", mountedAt);

            ServeUntilEnter(vfs.Value);
            return ReturnCode.Success;
        }

        //What both mount verbs start with: what will serve the mount (--provider) and where (--mount), both checked
        //before anything is loaded or mounted, so a bad one fails at once with the reason (gh review F51). The provider
        //is also asked whether it can serve here at all, and says what the user should know about it: a missing Dokan
        //driver used to be found only after the partitions were loaded, which for a large image is after its index was
        //built.
        private static bool TryCreateVfs(MountVerb options, out Lazy<IVFS> vfs, out string error)
        {
            vfs = null!;
            if (!TryCreateMountProvider(options, out var provider, out error)) return false;
            if (!TryResolveMountPoint(options.MountPoint, provider, out var mountPoint, out error)) return false;

            try
            {
                provider.Prepare();
            }
            catch (MountProviderUnavailableException ex)
            {
                var alternative = provider is DokanMountProvider
                    ? " Or serve through the built-in SMB server, which needs no driver: --provider smb (Windows 11 24H2 or later)."
                    : "";
                throw new libClonezilla.FatalException(libClonezilla.FatalReason.MountProviderUnavailable, ex.Message + alternative);
            }

            //only an auto-chosen drive letter may silently fall back to another; a user-chosen one must not.
            //A null mount point stays null: OnDemandVFS picks a free letter at mount time, or, for a provider that
            //serves at a place of its own (an SMB share's network path), none.
            var mountPointWasAutoSelected = mountPoint == null;

            //a mount point left unusable by a killed mount of the other provider is cleared too (see OnDemandVFS)
            IMountProvider[] otherProviders = provider is DokanMountProvider ? [new SmbMountProvider(SmbBind.Default)] : [new DokanMountProvider()];

            vfs = new Lazy<IVFS>(() => new OnDemandVFS(PROGRAM_NAME, provider, mountPoint, mountPointWasAutoSelected, otherProviders));
            return true;
        }

        //--provider: what serves the mount. The tree it serves is built the same way whichever it is.
        private static bool TryCreateMountProvider(MountVerb options, out IMountProvider provider, out string error)
        {
            provider = null!;
            error = "";

            switch (options.Provider.Trim().ToLowerInvariant())
            {
                case "dokan":
                    if (options.SmbBind != null)
                    {
                        error = "--smb-bind only applies with --provider smb.";
                        return false;
                    }
                    provider = new DokanMountProvider();
                    return true;

                case "smb":
                    var bind = SmbBind.Default;
                    if (options.SmbBind != null && !SmbBind.TryParse(options.SmbBind, out bind, out error)) return false;
                    provider = new SmbMountProvider(bind);
                    return true;

                default:
                    error = $"'{options.Provider}' is not a mount provider. --provider takes dokan or smb.";
                    return false;
            }
        }

        //Says where the mount is, and returns it: a drive letter (the fallback can land the mount on a different one
        //than requested), a folder, or an SMB share's network path. A provider that cannot mount on this machine (an SMB
        //share on a Windows that can't connect to its port) says where other machines find it.
        private static string ReportMounted(IVFS vfs)
        {
            var mountedAt = vfs.RootFolder.Value.MountPoint;
            Log.Information(vfs.Provider.MountsLocally
                ? $"Mounting complete. Mounted to: {mountedAt}"
                : $"Mounting complete. Served at: {mountedAt} (not mounted on this machine)");
            return mountedAt;
        }

        //kept for the life of the process: disposing one stops it listening
        static readonly List<IDisposable> unmountOnSignals = [];

        //Serve until Enter (or Ctrl+C), then unmount cleanly. Process exit drops a Dokan volume anyway, but only a
        //clean unmount removes a FOLDER mount point's reparse point (otherwise the folder is left as a dead mount
        //point until the next mount clears it - gh review F51), and only a clean unmount ends this logon session's
        //connection to an SMB share (otherwise it is left disconnected, with the drive letter it was given if any,
        //until the next mount removes it). So the console window being closed, a logoff and a shutdown unmount too:
        //Windows gives a process a few seconds.
        private static void ServeUntilEnter(IVFS vfs)
        {
            Console.CancelKeyPress += (_, _) => vfs.Unmount();
            foreach (var signal in new[] { PosixSignal.SIGHUP, PosixSignal.SIGTERM })
            {
                try { unmountOnSignals.Add(PosixSignalRegistration.Create(signal, _ => vfs.Unmount())); } catch { }
            }

            Console.WriteLine("Running. Press Enter to exit.");
            if (Console.ReadLine() == null)
            {
                //No console input: stdin is at end of file (Task Scheduler, a service wrapper, a redirected launch).
                //ReadLine returned at once, and the mount used to end straight after mounting with exit code 0. Serve
                //until Ctrl+C or the process is stopped instead (gh review F54).
                Log.Information("stdin is at end of file, so Enter cannot end the mount; serving until Ctrl+C or the process is stopped.");
                Thread.Sleep(Timeout.Infinite);
            }

            vfs.Unmount();
        }

        //Validates and normalises a user-supplied --mount value before anything is loaded or mounted (gh review
        //F51). A drive letter, which every provider mounts at, written L, L:, L:\ or L:/ becomes "L:\". Anything else
        //is for the provider to take or refuse: Dokan mounts on an existing, empty folder on NTFS; an SMB share only
        //at a letter. Null (the provider's default, decided at mount time) passes through.
        private static bool TryResolveMountPoint(string? requested, IMountProvider provider, out string? mountPoint, out string error)
        {
            mountPoint = null;
            error = "";
            if (requested == null) return true;

            if (MountPoints.TryParseDriveLetter(requested, out var letter))
            {
                mountPoint = letter;
                return true;
            }

            if (!provider.TryResolveMountPoint(requested, out var resolved, out error)) return false;

            mountPoint = resolved;
            return true;
        }

        private static void ExtractPartitionImage(ExtractPartitionImage extractPartitionImageOptions)
        {
            if (extractPartitionImageOptions.InputPaths == null) throw new Exception($"{nameof(extractPartitionImageOptions.InputPaths)} not specified.");
            if (extractPartitionImageOptions.OutputFolder == null) throw new Exception($"{nameof(extractPartitionImageOptions.OutputFolder)} not specified.");

            //headless for every input: nothing here mounts (gh review F46)
            var containers = PartitionContainer.FromPaths(
                                extractPartitionImageOptions.InputPaths.ToList(),
                                CacheFolder,
                                extractPartitionImageOptions.PartitionsToExtract.ToList(),
                                false,
                                extractPartitionImageOptions.ProcessTrailingNulls);

            //created only now that the inputs have loaded, so a bad input leaves no empty folder behind (gh review F58)
            Directory.CreateDirectory(extractPartitionImageOptions.OutputFolder);

            containers
                .ForEach(container =>
                {
                    var partitionsToExtract = container.Partitions;

                    partitionsToExtract
                        .ForEach(partition =>
                        {
                            string outputFilename;
                            if (containers.Count == 1)
                            {
                                outputFilename = Path.Combine(extractPartitionImageOptions.OutputFolder, $"{partition.PartitionName}.img");
                            }
                            else
                            {
                                outputFilename = Path.Combine(extractPartitionImageOptions.OutputFolder, $"{container.ContainerName}.{partition.PartitionName}.img");
                            }


                            var makeSparse = !extractPartitionImageOptions.NoSparseOutput;
                            partition.ExtractToFile(outputFilename, makeSparse);
                        });
                });
        }

        private static ReturnCode ExtractFiles(ExtractFiles extractOptions)
        {
            if (extractOptions.InputPaths == null) throw new Exception($"{nameof(extractOptions.InputPaths)} not specified.");

            var inputPaths = extractOptions.InputPaths.ToList();
            var outputRoot = ResolveExtractOutputRoot(extractOptions.OutputFolder, inputPaths);
            var outputRootFull = Path.GetFullPath(outputRoot);

            var filter = new PathGlobFilter(extractOptions.Include, extractOptions.Exclude);

            //Headless for every input: extract enumerates and copies streams in-process and never mounts, so Dokan
            //is not needed. (Compressed image files used to be decompressed through a temp mount - gh review F46.)
            var containers = PartitionContainer.FromPaths(
                                inputPaths,
                                CacheFolder,
                                extractOptions.PartitionsToExtract.ToList(),
                                true,   //random access: we seek to scattered individual files
                                extractOptions.ProcessTrailingNulls);

            //created only now that the inputs have loaded, so a bad input leaves no empty folder behind (gh review F58)
            Directory.CreateDirectory(outputRoot);

            long totalFiles = 0;
            long totalBytes = 0;
            long failedFiles = 0;
            long filesMissingData = 0;   //extracted files whose data isn't all in the image (ArchiveEntry.MissingData)

            //Destinations already claimed, case-insensitively, across the whole extract. Shared (not
            //per-partition) so --flatten collisions between two partitions are caught too (gh review F11).
            var seenDestinations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            containers.ForEach(container =>
            {
                container.Partitions.ForEach(partition =>
                {
                    var containerName = container.ContainerName;
                    var partitionName = partition.PartitionName;

                    //preserve-mode output nests under a partition-named folder; prefix with the container
                    //name too when several containers could otherwise collide on the same partition name.
                    var prefix = containers.Count == 1 ? partitionName : $"{containerName}.{partitionName}";

                    List<ArchiveEntry> SelectMatches(IEnumerable<ArchiveEntry> files) => files
                        .Where(e => !e.IsFolder)
                        .Where(e => !e.IsAltStream)   //a stream follows its file instead (ExtractAlternateStreams)
                        .Where(e => !ArchivePath.GetFileName(e.Path).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
                        .Where(e => IsExtractableToFile(e.Path))
                        .Where(e => filter.Matches(ArchivePath.Join(containerName, partitionName, e.Path)))
                        .ToList();

                    //A file whose name has a ':' (legal on Linux) can't be written on Windows: the name would make it a
                    //stream of another file. Such files are skipped, so say how many, rather than leave them out silently.
                    void ReportUnwritableNames(IEnumerable<ArchiveEntry> files)
                    {
                        var skipped = files.Count(e => !e.IsFolder && !e.IsAltStream && e.Path.Contains(':')
                                                       && filter.Matches(ArchivePath.Join(containerName, partitionName, e.Path)));
                        if (skipped > 0)
                        {
                            Log.Warning($"[{containerName}] [{partitionName}] Skipped {skipped:N0} file(s) whose names contain ':', which Windows can't use in a file name. The mount serves them under their names.");
                        }
                    }

                    IExtractor? extractor = null;
                    try
                    {
                        //With the partition's file list already cached, the matches are known before any native
                        //worker opens: nothing to extract means no extractor at all, and a few files need only a few
                        //workers. Each worker parses the filesystem on open, and all eight used to open even for a
                        //single file (gh review F35).
                        List<ArchiveEntry>? matches = null;
                        var allEntries = partition.PartitionCache?.GetFileList();
                        if (allEntries != null)
                        {
                            allEntries = UnavailableEntries.Exclude(allEntries, $"[{containerName}] [{partitionName}]");
                            matches = SelectMatches(allEntries);
                            ReportUnwritableNames(allEntries);
                            if (matches.Count == 0)
                            {
                                Log.Information($"[{containerName}] [{partitionName}] No files matched.");
                                return;
                            }
                        }

                        //At most MountWorkerCount (not ListingWorkerCount): the same pool serves the file list AND
                        //the parallel content reads below. The workers read through the same lock-free cursors
                        //as the mount path (a SharedStream view here made them decode one file at a time - gh
                        //review F7).
                        extractor = DetermineExtractor.FindExtractor(
                            partition.CreateReaderFactory(),
                            Math.Min(DetermineExtractor.MountWorkerCount, matches?.Count ?? int.MaxValue));

                        if (extractor is not IFileListProvider fileListProvider)
                        {
                            Log.Error($"[{containerName}] [{partitionName}] Could not find a suitable extractor for this partition. Skipping.");
                            return;
                        }

                        //not cached: list through the extractor, which also caches the list for next time, as list does
                        allEntries ??= UnavailableEntries.Exclude(partition.GetFilesInPartition(fileListProvider).ToList(), $"[{containerName}] [{partitionName}]");
                        if (matches == null)
                        {
                            matches = SelectMatches(allEntries);
                            ReportUnwritableNames(allEntries);
                        }

                        if (matches.Count == 0)
                        {
                            Log.Information($"[{containerName}] [{partitionName}] No files matched.");
                            return;
                        }

                        Log.Information($"[{containerName}] [{partitionName}] Extracting {matches.Count} file(s) to: {outputRoot}");

                        var localExtractor = extractor;

                        //what each extracted file became (archive path -> destination), for its streams to follow it
                        var extracted = new System.Collections.Concurrent.ConcurrentDictionary<string, (string Destination, ArchiveEntry Entry)>(StringComparer.Ordinal);

                        //Each iteration owns its own PooledNativeItemStream and reads it on one thread; the
                        //worker pool serialises native access. This is the concurrency model the mount path
                        //exercises under the ConcurrentBleedStress gate.
                        Parallel.ForEach(
                            matches,
                            new ParallelOptions { MaxDegreeOfParallelism = DetermineExtractor.MountWorkerCount },
                            entry =>
                            {
                                var desired = extractOptions.Flatten
                                    ? Path.Combine(outputRoot, Path.GetFileName(entry.Path))
                                    : Path.Combine(outputRoot, prefix, entry.Path);

                                //Never write outside the output folder. Entry paths come straight from the
                                //archive; a rooted path or a ".." segment would otherwise let Path.Combine /
                                //File.Create escape the root. No supported 7-Zip handler emits such a name
                                //today, but this is the cheap backstop (gh review F44).
                                if (!IsInsideRoot(Path.GetFullPath(desired), outputRootFull))
                                {
                                    Interlocked.Increment(ref failedFiles);
                                    Log.Warning($"[{containerName}] [{partitionName}] Refusing to extract '{entry.Path}': it resolves outside the output folder.");
                                    return;
                                }

                                var destination = ResolveUniqueDestination(desired, seenDestinations);
                                if (!string.Equals(destination, desired, StringComparison.Ordinal))
                                    Log.Warning($"[{containerName}] [{partitionName}] Output name collision for '{entry.Path}'; writing as '{Path.GetFileName(destination)}' so it does not overwrite another extracted file.");

                                try
                                {
                                    var destinationDir = Path.GetDirectoryName(destination);
                                    if (destinationDir != null) Directory.CreateDirectory(destinationDir);

                                    //Written whole or not at all: a file that fails to read used to leave an empty
                                    //or cut-short file behind, looking extracted.
                                    using (var source = localExtractor.Extract(entry.Path, entry.MissingData))
                                    {
                                        StreamUtility.CopyToFileWhole(source, destination, Buffers.ARBITRARY_LARGE_SIZE_BUFFER);
                                    }

                                    TrySetTimestamps(destination, entry);
                                    extracted[entry.Path] = (destination, entry);

                                    if (entry.MissingData) Interlocked.Increment(ref filesMissingData);
                                    Interlocked.Increment(ref totalFiles);
                                    Interlocked.Add(ref totalBytes, entry.Size);
                                }
                                catch (Exception ex)
                                {
                                    //one unwritable name (odd characters, path too long, ...) must not abort
                                    //the whole extract - report it and carry on.
                                    Interlocked.Increment(ref failedFiles);
                                    Log.Warning($"[{containerName}] [{partitionName}] Could not extract '{entry.Path}': {ex.Message}");
                                }
                            });

                        var streamFailures = ExtractAlternateStreams(
                            $"[{containerName}] [{partitionName}]", allEntries, localExtractor, extracted,
                            extractOptions.Flatten ? null : Path.Combine(outputRoot, prefix), outputRootFull);
                        Interlocked.Add(ref failedFiles, streamFailures);
                    }
                    catch (NotAnArchiveException)
                    {
                        //expected: this partition has no filesystem 7-Zip can browse (e.g. a raw bios_grub partition).
                        Log.Information($"[{containerName}] [{partitionName}] No browsable filesystem found in this partition. Nothing to extract.");
                    }
                    finally
                    {
                        (extractor as IDisposable)?.Dispose();
                    }
                });
            });

            //a typo in an --include otherwise just extracts less, silently (gh review F55)
            foreach (var pattern in filter.UnmatchedIncludes())
            {
                Log.Warning($"--include \"{pattern}\" matched no files.");
            }

            Log.Information($"Extracted {totalFiles} file(s), {totalBytes.BytesToString()}, to: {outputRoot}");
            if (filesMissingData > 0)
            {
                //written, but not whole: the image doesn't hold all of their data (reported when the partition was listed)
                Log.Warning($"{filesMissingData} of the extracted file(s) have data that isn't in the image, so those parts were written as zeros. The log file lists the partition's files with missing data.");
            }
            if (failedFiles > 0)
            {
                //Non-zero exit so a caller/script can tell a partial extract from a clean one (gh review F17).
                Log.Warning($"{failedFiles} file(s) could not be extracted (see warnings above).");
                return ReturnCode.PartialFailure;
            }

            return ReturnCode.Success;
        }

        //Both extract modes can map two archive entries onto one host path: --flatten collapses different
        //directories onto a single filename, and preserve mode collides when a case-SENSITIVE source
        //filesystem (ext4/xfs) holds names differing only in case, which NTFS treats as one file. Hand
        //back a unique path (suffixing " (2)", " (3)", ...) so the second writer never silently overwrites
        //the first (gh review F11). Thread-safe: called from the parallel extract loop.
        private static string ResolveUniqueDestination(string destination, HashSet<string> taken)
        {
            lock (taken)
            {
                if (taken.Add(destination)) return destination;

                var dir = Path.GetDirectoryName(destination) ?? "";
                var stem = Path.GetFileNameWithoutExtension(destination);
                var ext = Path.GetExtension(destination);
                for (var i = 2; ; i++)
                {
                    var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
                    if (taken.Add(candidate)) return candidate;
                }
            }
        }

        //Writes each alternate data stream (NTFS "file:stream") into its extracted file or folder, as a copy on Windows
        //keeps them: "destination:name". Only after every file is written, since writing a stream creates its file, and
        //only for a file or folder this extract wrote. Returns how many streams failed.
        //
        //The streams of NTFS's own [SYSTEM] metafiles are its internals - $BadClus:$Bad is as long as the whole volume -
        //so they stay out. So do the streams Windows lists nowhere (ArchiveEntry.Unlisted), which a Windows copy leaves
        //behind. An output file system without streams (FAT, exFAT) keeps the files and drops their streams, as Windows
        //does when it copies to one.
        private static long ExtractAlternateStreams(string name, List<ArchiveEntry> allEntries, IExtractor extractor,
            System.Collections.Concurrent.ConcurrentDictionary<string, (string Destination, ArchiveEntry Entry)> extracted,
            string? partitionOutputFolder, string outputRootFull)
        {
            var hosts = new List<StreamHost>();
            foreach (var streams in allEntries
                .Where(e => e.IsAltStream && !e.Unlisted && !e.Path.StartsWith(@"[SYSTEM]\", StringComparison.Ordinal))
                .GroupBy(e => ArchiveEntry.SplitAltStreamPath(e.Path).HostPath, StringComparer.Ordinal))
            {
                if (extracted.TryGetValue(streams.Key, out var file))
                {
                    hosts.Add(new StreamHost(file.Destination, file.Entry, streams.ToList()));
                    continue;
                }

                //a folder's streams (the partition root's, for ""), onto a folder this extract created; --flatten keeps no folders
                if (partitionOutputFolder == null) continue;
                var folder = Path.GetFullPath(Path.Combine(partitionOutputFolder, streams.Key));
                if (Directory.Exists(folder) && IsInsideRoot(folder, outputRootFull)) hosts.Add(new StreamHost(folder, null, streams.ToList()));
            }
            if (hosts.Count == 0) return 0;

            var streamCount = hosts.Sum(host => host.Streams.Count);
            if (!VolumeFeatures.SupportsNamedStreams(outputRootFull))
            {
                Log.Information($"{name} The output folder's file system has no alternate data streams, so the extracted files' {streamCount:N0} stream(s) were not written.");
                return 0;
            }

            long written = 0;
            long failed = 0;
            Parallel.ForEach(
                hosts,
                new ParallelOptions { MaxDegreeOfParallelism = DetermineExtractor.MountWorkerCount },
                host =>
                {
                    foreach (var stream in host.Streams)
                    {
                        try
                        {
                            var streamName = ArchiveEntry.SplitAltStreamPath(stream.Path).StreamName;
                            using var source = extractor.Extract(stream.Path, stream.MissingData);
                            StreamUtility.CopyToStreamWhole(source, $"{host.Destination}:{streamName}", Buffers.ARBITRARY_LARGE_SIZE_BUFFER);
                            Interlocked.Increment(ref written);
                        }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failed);
                            Log.Warning($"{name} Could not extract the stream '{stream.Path}': {ex.Message}");
                        }
                    }

                    //writing a stream updates its file's last-write time
                    if (host.File != null) TrySetTimestamps(host.Destination, host.File);
                });

            Log.Information($"{name} Wrote {written:N0} alternate data stream(s) into the extracted files.");
            return failed;
        }

        //an extracted file or folder and the alternate data streams to write into it (File is null for a folder)
        sealed record StreamHost(string Destination, ArchiveEntry? File, List<ArchiveEntry> Streams);

        //Skip archive entries that can't be written as a distinct file on the host: names containing ':' (alternate data
        //streams are selected out before this and follow their file - see ExtractAlternateStreams; any other ':' would
        //make File.Create write a stream of a different file), and the '.'/'..' pseudo-entries the NTFS handler emits.
        //Real files - including NTFS $-metafiles - are kept.
        private static bool IsExtractableToFile(string archivePath)
        {
            var leaf = ArchivePath.GetFileName(archivePath);
            if (leaf is "." or "..") return false;
            if (archivePath.Contains(':')) return false;
            if (Path.IsPathRooted(archivePath)) return false;   //a rooted archive name would escape the output root
            return true;
        }

        //True when fullPath is the output root itself or lies within it. Both arguments must already be
        //fully-qualified. Guards the extract destination against archive names that resolve outside the
        //output folder (gh review F44).
        private static bool IsInsideRoot(string fullPath, string fullRoot)
        {
            if (string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase)) return true;

            var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
        }

        //Resolve the extract output folder. An explicit -o wins; otherwise default to a new subfolder in the
        //current directory named after the input (the folder's name, or a file's name without its extension),
        //never writing into the input itself.
        private static string ResolveExtractOutputRoot(string? outputOption, List<string> inputPaths)
        {
            if (!string.IsNullOrWhiteSpace(outputOption)) return outputOption;

            var firstInput = inputPaths.First().TrimEnd('\\', '/');
            var baseName = Directory.Exists(firstInput)
                ? new DirectoryInfo(firstInput).Name
                : StripImageExtensions(Path.GetFileName(firstInput));
            if (string.IsNullOrWhiteSpace(baseName)) baseName = "extracted";

            var candidate = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), baseName));

            //Never the input itself, a folder inside it, or an existing FILE: stripping one extension turned
            //sda.img.gz into sda.img, which is often a real file sitting right next to it (gh review F58).
            var inputFull = Path.GetFullPath(firstInput);
            if (candidate.Equals(inputFull, StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith(inputFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                File.Exists(candidate))
            {
                candidate = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), baseName + "-extracted"));
            }

            return candidate;
        }

        //Compression, split-volume and raw-image extensions, peeled repeatedly from a file name to name its default
        //extract folder: sda.img.gz -> sda, sda1.ntfs-ptcl-img.gz.aa -> sda1.ntfs-ptcl-img.
        static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".gz", ".bz2", ".xz", ".zst", ".zstd", ".lz4", ".lzip", ".lz", ".uncomp", ".aa", ".img", ".image", ".dd", ".raw",
        };

        static string StripImageExtensions(string fileName)
        {
            var name = fileName;
            while (ImageExtensions.Contains(Path.GetExtension(name)) && Path.GetFileNameWithoutExtension(name).Length > 0)
            {
                name = Path.GetFileNameWithoutExtension(name);
            }
            return name;
        }

        private static void TrySetTimestamps(string path, ArchiveEntry entry)
        {
            //best-effort: some entries carry no/degenerate timestamps, and pre-1601 dates are invalid for
            //the Win32 filetime APIs - the try/catch keeps extraction going regardless.
            try
            {
                if (entry.Modified > DateTime.MinValue) File.SetLastWriteTimeUtc(path, DateTime.SpecifyKind(entry.Modified, DateTimeKind.Utc));
                if (entry.Created > DateTime.MinValue) File.SetCreationTimeUtc(path, DateTime.SpecifyKind(entry.Created, DateTimeKind.Utc));
            }
            catch { }
        }

        private static ReturnCode HandleErrors(IEnumerable<Error> obj)
        {
            var errors = obj.ToList();

            //help and version requests are not failures
            if (errors.All(e => e is HelpRequestedError or HelpVerbRequestedError or VersionRequestedError))
            {
                return ReturnCode.Success;
            }

            var msg = errors
                        .Select(e => e.ToString() ?? "")
                        .ToString(Environment.NewLine);
            Log.Error(msg);

            return ReturnCode.InvalidArguments;
        }
    }
}
