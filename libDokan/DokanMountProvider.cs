using DokanNet;
using DokanNet.Logging;
using libDokan.VFS;
using libVFS.Folders;
using libVFS.Mounting;
using Serilog;

namespace libDokan
{
    /// <summary>
    /// Serves a virtual file system through the Dokan driver: at a drive letter, or on an existing, empty folder of an
    /// NTFS volume. Programs see a local volume.
    /// </summary>
    public sealed class DokanMountProvider : IMountProvider
    {
        public string Name => "Dokan";

        public bool MountsLocally => true;

        public bool DefaultsToADriveLetter => true;

        public void Prepare()
        {
            try
            {
                using var dokan = new Dokan(new NullLogger());

                Log.Logger.Information($"Detected Dokan version {dokan.Version}, Driver version {dokan.DriverVersion}.");
            }
            catch (Exception ex)
            {
                throw new MountProviderUnavailableException(
                    $"Dokan driver not detected ({ex.Message}). Please install the version specified here: https://github.com/fiddyschmitt/clonezilla-util/releases/latest");
            }
        }

        //A folder mount point, which Dokan requires to be an existing, empty folder on NTFS - checked here, before
        //anything is loaded or mounted, so a bad one fails at once with the reason (gh review F51).
        public bool TryResolveMountPoint(string requested, out string mountPoint, out string error)
        {
            mountPoint = "";
            error = "";

            const string expected = @"A mount point must be a drive letter (e.g. L:\) or an existing, empty folder on an NTFS volume.";
            try
            {
                var folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(requested.Trim()));

                //A DEAD mount point (left by a run that was killed before it could unmount) is accepted: the mount
                //clears it back to the empty folder it was. A live mount point or a link is refused.
                var deadMountPoint = Utility.IsDeadVolumeMountPoint(folder);

                if (!Directory.Exists(folder))
                    error = $"The mount point folder '{folder}' does not exist. {expected}";
                else if (!deadMountPoint && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                    error = $"The mount point folder '{folder}' is already a mount point or link. {expected}";
                else if (!deadMountPoint && Directory.EnumerateFileSystemEntries(folder).Any())
                    error = $"The mount point folder '{folder}' is not empty. {expected}";
                else if (!libCommon.Utility.IsOnNTFS(folder))
                    error = $"The mount point folder '{folder}' is not on an NTFS volume. {expected}";
                else
                    mountPoint = folder;
            }
            catch (Exception ex)
            {
                error = $"'{requested}' cannot be used as a mount point ({ex.Message}). {expected}";
            }

            return mountPoint.Length > 0;
        }

        public void ClearDeadMount(string mountPoint)
        {
            if (mountPoint.Length == 0) return;

            //A folder mount point whose process was killed (or crashed) before unmounting stays behind as a dead
            //volume mount point: the folder can't be opened, and Dokan can't mount there again. Nothing answers
            //behind it, so turning it back into the plain folder harms nobody - the folder analogue of clearing
            //a dead Dokan letter below. (TryMount reports a clearing that failed.)
            try
            {
                if (!MountPoints.IsDriveLetter(mountPoint) && Utility.IsDeadVolumeMountPoint(mountPoint)
                    && Utility.TryClearVolumeMountPoint(mountPoint, out _))
                {
                    Log.Information($"{mountPoint} was a dead mount point left by an earlier run that did not unmount; cleared it.");
                }
            }
            catch { }

            //The letter is not answering (the caller checked), but a dead Dokan mount entry can still be registered
            //there (e.g. its owner died without unmounting), which makes a Mount() there fail. Clearing a dead
            //entry harms nobody - this is the ONLY case where RemoveMountPoint is used. A live
            //volume can still appear between the caller's check and its mount; its sentinel
            //probe afterwards catches that (we'd be the squatter, and our sentinel wouldn't serve).
            try
            {
                using var dokan = new Dokan(new NullLogger());
                dokan.RemoveMountPoint(mountPoint);
            }
            catch { }   //no Dokan here, so no Dokan entry either
        }

        public IMount? TryMount(string volumeLabel, RootFolder root, string mountPoint, out string failureReason)
        {
            var isDriveLetter = MountPoints.IsDriveLetter(mountPoint);

            ClearDeadMount(mountPoint);
            if (!isDriveLetter && Utility.IsDeadVolumeMountPoint(mountPoint) && !Utility.TryClearVolumeMountPoint(mountPoint, out var clearError))
            {
                failureReason = $"it is a dead mount point left by an earlier run that did not unmount, and clearing it failed: {clearError}";
                return null;
            }

            var vfs = new DokanVFS(volumeLabel, root);

            //Signalled to abandon a failed attempt, or to unmount (ends the task, which unmounts via the using).
            //Deliberately not disposed: on success the mount (and this handle) live for the process lifetime.
            var stopMount = new ManualResetEvent(false);

            var mountTask = Task.Factory.StartNew(() =>
            {
                try
                {
                    using var dokan = new Dokan(new NullLogger());
                    var dokanBuilder = new DokanInstanceBuilder(dokan)
                        .ConfigureOptions(options =>
                        {
                            //Didn't get mount as network to work
                            //FPS 22/11/2025: Got a bit closer by installing the network driver: .\dokanctl.exe /i n
                            //options.Options = DokanOptions.WriteProtection | DokanOptions.NetworkDrive | DokanOptions.MountManager;
                            //options.UNCName = @"\myfs\dokan";

                            //AltStream: NTFS alternate data streams are opened as "file:stream" and listed by FindStreams,
                            //as on Windows. Without it Dokan rejects any name containing ':' (ERROR_INVALID_PARAMETER).
                            options.Options = DokanOptions.WriteProtection | DokanOptions.AltStream;
                            options.MountPoint = mountPoint;

                            //Make the per-operation timeout explicit instead of relying on the driver
                            //default (15s). After the Dokan layer fixes, callbacks are fast and
                            //non-blocking, so this is just a safety net before Dokan abandons an IRP
                            //(which surfaces to the app as 0x800705AA); 20s is generous for one read. Shared
                            //with DokanVFS's read watchdog, which extends slow reads by the same amount.
                            options.TimeOut = TimeSpan.FromMilliseconds(DokanVFS.OperationTimeoutMs);

                            //Leave SingleThread at its default (false): Dokan dispatches callbacks on
                            //multiple threads, so concurrent reads/lookups are not serialised.
                        });
                    using var dokanInstance = dokanBuilder.Build(vfs);

                    //DokanNet 2.3.0.3 crashes on any stream FindStreams lists; route the listing around it (see the class)
                    DokanFindStreamsFix.TryInstall(dokanInstance, vfs);

                    stopMount.WaitOne();
                }
                catch (Exception ex)
                {
                    Log.Error(ex.ToString());
                }
            }, TaskCreationOptions.LongRunning);

            //A drive letter appears only once mounted, so wait for it. A folder exists before the mount, so for it
            //the caller's sentinel appearing is the only sign the mount is up (hence its long SettleTime).
            if (isDriveLetter && !MountPoints.WaitForFolderToExist(mountPoint, TimeSpan.FromSeconds(30)))
            {
                failureReason = "the mount point did not appear within 30 seconds (the Dokan mount likely failed; see any errors above)";
                stopMount.Set();
                return null;
            }

            failureReason = "";
            return new DokanMount(mountPoint, stopMount, mountTask);
        }

        sealed class DokanMount(string mountPoint, ManualResetEvent stopMount, Task mountTask) : IMount
        {
            ManualResetEvent? activeStopMount = stopMount;

            public string MountPoint => mountPoint;

            //our own mount may still be settling for a moment after a letter appears; a folder gets the full mount wait
            public TimeSpan SettleTime => MountPoints.IsDriveLetter(mountPoint) ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);

            /// <summary>
            /// Stops serving, waits (up to 15 s) for Dokan to unmount, and leaves a folder mount point as the plain
            /// folder it was. Process exit drops the volume anyway, but not a FOLDER mount point's reparse point: even a
            /// clean Dokan unmount leaves that behind when unelevated (observed with Dokan 2.3.1), and the folder then
            /// can't be opened until the next mount clears it (gh review F51).
            /// </summary>
            public void Unmount()
            {
                var stop = Interlocked.Exchange(ref activeStopMount, null);
                if (stop == null) return;   //already unmounted

                stop.Set();
                if (!mountTask.Wait(TimeSpan.FromSeconds(15)))
                {
                    Log.Warning($"The virtual file system at {mountPoint} did not unmount within 15 seconds; exiting anyway.");
                    return;
                }

                if (!MountPoints.IsDriveLetter(mountPoint) && Utility.IsDeadVolumeMountPoint(mountPoint))
                {
                    if (Utility.TryClearVolumeMountPoint(mountPoint, out var clearError))
                        Log.Debug($"Unmounted {mountPoint} and restored the plain folder.");
                    else
                        Log.Warning($"Unmounted {mountPoint}, but could not restore the plain folder ({clearError}); the next mount there will clear it.");
                }
            }
        }
    }
}
