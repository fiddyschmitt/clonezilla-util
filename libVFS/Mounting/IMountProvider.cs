using libVFS.Folders;

namespace libVFS.Mounting
{
    /// <summary>
    /// A way of serving a virtual file system's tree to the programs of this machine (or of others): the Dokan driver,
    /// or an SMB server. A provider knows nothing of what the tree holds or where it came from, and the tree knows
    /// nothing of the provider: <see cref="RootFolder"/> and its entries are all that pass between them.
    /// </summary>
    public interface IMountProvider
    {
        /// <summary>The provider's name in messages: "Dokan", "SMB".</summary>
        string Name { get; }

        /// <summary>
        /// Whether programs on this machine can open what the provider serves, at a mount point. False when it serves
        /// only other machines (an SMB share on a Windows that cannot connect to the share's port): no mount point is
        /// then chosen or checked, and <see cref="TryMount"/> is given an empty one.
        /// </summary>
        bool MountsLocally { get; }

        /// <summary>
        /// Where the provider mounts when the user names no mount point. True: at a free drive letter, which the caller
        /// picks. False: at a place of its own that only the mount can name (an SMB share's network path), so
        /// <see cref="TryMount"/> is given an empty mount point and <see cref="IMount.MountPoint"/> says where it is.
        /// </summary>
        bool DefaultsToADriveLetter { get; }

        /// <summary>
        /// Checks, before anything is loaded, that the provider can serve on this machine, and tells the user what they
        /// should know about serving this way. Throws <see cref="MountProviderUnavailableException"/> when it cannot
        /// serve at all (the Dokan driver isn't installed).
        /// </summary>
        void Prepare();

        /// <summary>
        /// Validates a mount point the user asked for that is not a drive letter (those are for every provider, see
        /// <see cref="MountPoints.TryParseDriveLetter"/>), and gives it in the form <see cref="TryMount"/> takes. False,
        /// with the reason, when this provider cannot mount there.
        /// </summary>
        bool TryResolveMountPoint(string requested, out string mountPoint, out string error);

        /// <summary>
        /// Clears what a mount of this provider left at <paramref name="mountPoint"/> when its process ended without
        /// unmounting (it was killed): a drive letter still mapped to a share that is gone, a dead Dokan entry. Nothing
        /// answers there now (the caller checked), so this harms nobody. It is asked of every provider before any of
        /// them mounts there: a letter left by one is in the way of another. A provider may clear what its killed
        /// mounts left elsewhere while it is at it, but never anything of a mount being served. Does nothing when there
        /// is nothing of its own to clear, and never throws.
        /// </summary>
        void ClearDeadMount(string mountPoint);

        /// <summary>
        /// Starts serving <paramref name="root"/> at <paramref name="mountPoint"/>: a drive letter as "L:\", what
        /// <see cref="TryResolveMountPoint"/> gave, or nothing, for the provider's own place (see
        /// <see cref="DefaultsToADriveLetter"/>). Returns once the mount point should answer, or null with the reason
        /// when it could not be mounted there. The caller then checks that the volume answering there is this one.
        /// </summary>
        IMount? TryMount(string volumeLabel, RootFolder root, string mountPoint, out string failureReason);
    }

    /// <summary>A virtual file system being served by an <see cref="IMountProvider"/>.</summary>
    public interface IMount
    {
        /// <summary>Where the files are: a drive letter ("L:\"), a folder, or a share's network path
        /// (\\server\share); for a provider that does not mount locally (<see cref="IMountProvider.MountsLocally"/>),
        /// where other machines find them.</summary>
        string MountPoint { get; }

        /// <summary>How long, after <see cref="IMountProvider.TryMount"/> returned, the tree may take to answer at the
        /// mount point.</summary>
        TimeSpan SettleTime { get; }

        /// <summary>Stops serving and waits (bounded) for the mount point to be given back. Safe to call again.</summary>
        void Unmount();
    }

    /// <summary>A mount provider that cannot serve on this machine at all, with what to do about it.</summary>
    public class MountProviderUnavailableException(string message) : Exception(message)
    {
    }
}
