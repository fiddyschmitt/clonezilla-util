using libCommon;
using libVFS;
using libVFS.Folders;
using libVFS.Mounting;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace libClonezilla.VFS
{
    /// <summary>
    /// The virtual file system, mounted the first time its root is asked for. It builds the tree's root and has a mount
    /// provider (Dokan, SMB) serve it; what the provider is makes no difference to anything put in the tree.
    /// </summary>
    public class OnDemandVFS : IVFS
    {
        const int MaxMountAttempts = 3;

        /// <param name="otherProviders">The mount providers not serving this time. A mount of theirs that was killed can
        /// have left the mount point unusable (a drive letter still mapped to a share that is gone), so each is asked to
        /// clear what it left before <paramref name="provider"/> mounts there.</param>
        public OnDemandVFS(string programName, IMountProvider provider, string? mountPoint, bool allowMountPointFallback = false, IReadOnlyList<IMountProvider>? otherProviders = null)
        {
            ProgramName = programName;
            Provider = provider;
            OtherProviders = otherProviders ?? [];
            MountPoint = mountPoint;    //null = where the provider mounts by default: a free drive letter picked at mount time, or a place of its own
            AllowMountPointFallback = allowMountPointFallback;

            //(the caller has had the provider check that it can serve here: IMountProvider.Prepare)

            //requesting the root will trigger the Virtual File System to be created
            RootFolder = new Lazy<RootFolder>(() =>
            {
                //nothing on this machine can open what the provider serves (an SMB share on a Windows that can't connect
                //to its port), so there is no mount point to choose, check or probe: it is served for other machines
                if (!Provider.MountsLocally) return ServeWithoutMountPoint();

                //No mount point was asked for: a free drive letter, or none at all for a provider that serves at a place
                //of its own (an SMB share's network path), whose mount then says where it is.
                //
                //An auto letter is chosen HERE, at mount time - not at construction time. The gap
                //between choosing a letter and mounting it is where another process can pick (or be
                //granted) the same letter; under heavy load that gap used to stretch to minutes and
                //two clonezilla-util processes collided on one letter (2026-07-17, Investigation I2
                //in PERFORMANCE_PLAN.md).
                string ChooseMountPoint(IEnumerable<string>? excluding = null)
                    => Provider.DefaultsToADriveLetter ? MountPoints.GetAvailableDriveLetter(excluding: excluding) : "";

                var candidateMountPoint = MountPoint ?? ChooseMountPoint();
                var triedMountPoints = new List<string>();

                for (var attempt = 1; ; attempt++)
                {
                    var root = TryMount(candidateMountPoint, out var failureReason);
                    if (root != null)
                    {
                        MountPoint = root.MountPoint;
                        return root;
                    }

                    var where = candidateMountPoint.Length > 0 ? $" at {candidateMountPoint}" : "";
                    Log.Warning($"Could not mount the virtual file system{where}: {failureReason}");

                    //a user-chosen mount point must not be silently substituted; an auto-chosen one can be
                    if (!AllowMountPointFallback || attempt >= MaxMountAttempts)
                    {
                        throw new FatalException(FatalReason.MountFailed, $"Could not mount the virtual file system{where}: {failureReason}");
                    }

                    triedMountPoints.Add(candidateMountPoint);
                    candidateMountPoint = ChooseMountPoint(excluding: triedMountPoints);
                    Log.Information(candidateMountPoint.Length > 0 ? $"Trying {candidateMountPoint} instead." : "Trying again.");
                }
            });
            TempFolderRoot = new Lazy<Folder>(() =>
            {
                var tempFolderRootName = Path.GetFileNameWithoutExtension(Path.GetRandomFileName());
                var tempFolderRoot = new UnlistedFolder(tempFolderRootName, RootFolder.Value);

                return tempFolderRoot;
            });
        }

        /// <summary>
        /// Mounts a fresh VFS at <paramref name="mountPoint"/> and verifies the volume that appears there
        /// is actually ours. The drive letter merely appearing is not proof: a foreign volume (e.g. rclone,
        /// subst, a network mapping - possibly from another session, invisible to the free-letter scan) can
        /// own the letter, in which case our paths "don't exist" on it and every subsequent open fails
        /// (this crashed a 4h run - see PERFORMANCE_PLAN.md Investigation I1). So the VFS plants a
        /// uniquely-named sentinel entry that only this instance can serve, and we probe for it through
        /// the mounted letter before declaring the mount good. This holds whatever the provider.
        /// </summary>
        RootFolder? TryMount(string mountPoint, out string failureReason)
        {
            //A drive letter ("L:\"), a mount point of the provider's own (a folder, for Dokan), or none: the provider
            //then serves at a place of its own, and its mount says where (an SMB share's network path). The caller
            //(Program.TryResolveMountPoint) normalises letters to that form and has had the provider check anything
            //else (gh review F51).
            var isDriveLetter = MountPoints.IsDriveLetter(mountPoint);

            //If a live volume currently answers at this letter, it belongs to someone - possibly
            //another clonezilla-util mid-serve. Never displace it: that destroys the other
            //process's mount out from under its open handles (2026-07-17: a slow ListContents
            //process did exactly this to the suite's L: mount mid-copy - Investigation I2). Report
            //the letter as unavailable instead; the caller retries elsewhere or fails fast. (Not for a
            //folder: an empty folder is exactly what Dokan needs there, so it always "exists".)
            var probeRoot = mountPoint.TrimEnd('\\') + "\\";
            if (isDriveLetter && Directory.Exists(probeRoot))
            {
                failureReason = "a live volume already answers at this mount point; refusing to displace it";
                return null;
            }

            //Nothing answers there, but a mount that was killed can have left the mount point taken all the same, and
            //what one provider left is in the way of another (a letter still mapped to an SMB share that is gone can't
            //be given to Dokan). The provider about to mount clears its own.
            if (mountPoint.Length > 0)
            {
                foreach (var other in OtherProviders) other.ClearDeadMount(mountPoint);
            }

            var root = new RootFolder(mountPoint);

            //unlisted: reachable by exact path but absent from directory listings
            var sentinelName = $"clonezilla-util-sentinel-{Guid.NewGuid():N}";
            _ = new UnlistedFolder(sentinelName, root);

            //The provider clears what a dead earlier run of its own left at the mount point, starts serving, and returns
            //once the mount point should answer. A live volume can still appear between the check above and its mount; the
            //sentinel probe below catches that (we'd be the squatter, and our sentinel wouldn't serve).
            var mount = Provider.TryMount(ProgramName, root, mountPoint, out failureReason);
            if (mount == null) return null;

            //where the provider put it (it was given no mount point, or the one it was given): the paths of
            //everything in the tree start there
            root.MountPoint = mount.MountPoint;

            //the mount point exists - but is the volume behind it OURS? Probe the sentinel that only this
            //VFS instance contains. Retried for as long as the provider says its mount may still be settling.
            var mountRoot = mount.MountPoint.TrimEnd('\\') + "\\";
            var sentinelPath = Path.Combine(mountRoot, sentinelName);
            var sentinelDeadline = DateTime.UtcNow + mount.SettleTime;
            var sentinelVisible = false;
            while (true)
            {
                try { sentinelVisible = Directory.Exists(sentinelPath); } catch { }
                if (sentinelVisible || DateTime.UtcNow > sentinelDeadline) break;
                Thread.Sleep(100);
            }

            if (!sentinelVisible && !isDriveLetter)
            {
                failureReason = mountPoint.Length > 0
                    ? $"the mount did not appear on the folder within {mount.SettleTime.TotalSeconds:N0} seconds (the {Provider.Name} mount likely failed; see any errors above)"
                    : $"nothing of ours answered at {mount.MountPoint} within {mount.SettleTime.TotalSeconds:N0} seconds (the {Provider.Name} mount likely failed; see any errors above)";
                mount.Unmount();
                return null;
            }

            if (!sentinelVisible)
            {
                var volumeDescription = "";
                try
                {
                    var drive = new DriveInfo(mountRoot);
                    volumeDescription = $" (label '{drive.VolumeLabel}', format {drive.DriveFormat})";
                }
                catch { }

                failureReason = $"it is already served by a foreign volume{volumeDescription} - e.g. rclone, subst or a network mapping, possibly from another session";
                mount.Unmount();
                return null;
            }

            activeMount = mount;
            failureReason = "";
            return root;
        }

        //Served, but with no mount point: see IMountProvider.MountsLocally. The tree's root then says where the
        //provider serves it (a share's UNC path).
        RootFolder ServeWithoutMountPoint()
        {
            var root = new RootFolder("");
            var mount = Provider.TryMount(ProgramName, root, "", out var failureReason)
                ?? throw new FatalException(FatalReason.MountFailed, $"Could not serve the virtual file system: {failureReason}");

            root.MountPoint = mount.MountPoint;
            MountPoint = mount.MountPoint;
            activeMount = mount;
            return root;
        }

        //The live mount (set once the tree is being served), for Unmount.
        IMount? activeMount;

        /// <summary>
        /// Stops serving and waits (bounded) for the provider to give the mount point back. Process exit drops a Dokan
        /// volume anyway, but not a FOLDER mount point's reparse point (gh review F51), nor this logon session's
        /// connection to an SMB share (and the drive letter it was given, if any), which would stay behind disconnected.
        /// </summary>
        public void Unmount()
        {
            var mount = Interlocked.Exchange(ref activeMount, null);
            mount?.Unmount();   //null: never mounted, or already unmounted
        }

        public string ProgramName
        { get; }
        public IMountProvider Provider { get; }
        public IReadOnlyList<IMountProvider> OtherProviders { get; }
        public string? MountPoint { get; private set; }
        public bool AllowMountPointFallback { get; }
        public Lazy<RootFolder> RootFolder { get; }
        public Lazy<Folder> TempFolderRoot { get; }

        public Folder CreateTempFolder()
        {
            var tempFolderName = Path.GetFileNameWithoutExtension(Path.GetRandomFileName());
            var tempFolder = new Folder(tempFolderName, TempFolderRoot.Value);

            return tempFolder;
        }
    }
}
