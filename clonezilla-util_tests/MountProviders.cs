using libSmbMount;

namespace clonezilla_util_tests
{
    /// <summary>
    /// What serves a test's mount. Every test that mounts is written once and run once per provider, in the same way:
    /// its class is abstract and takes the provider, and a class per provider (Name_Dokan, Name_Smb) runs it. So a
    /// provider can be picked out by class name (FullyQualifiedName~_Smb), and nothing a test checks is checked for one
    /// provider only, except where <see cref="MountProviders"/> says a provider cannot do it.
    /// <para>
    /// A test names no mount point of its own. Each provider mounts where <see cref="MountProviders.MountArguments"/>
    /// puts it, the exe says where that is when it has mounted, and the test builds its paths from there.
    /// </para>
    /// </summary>
    public enum MountProvider
    {
        /// <summary>The Dokan driver, at the tests' drive letter: programs see a local volume.</summary>
        Dokan,

        /// <summary>The built-in SMB server, where it serves when left to itself: at its share's network path
        /// (\\127.x.y.z\clonezilla-util), under no drive letter.</summary>
        Smb,
    }

    public static class MountProviders
    {
        /// <summary>The drive letter the tests mount at, where a provider mounts at one.</summary>
        public const string DriveLetter = @"L:\";

        /// <summary>What a mount verb's command line needs added to mount through the provider (starting with a
        /// space), for a command line that says itself where to mount.</summary>
        public static string Arguments(this MountProvider provider) => provider == MountProvider.Smb ? " --provider smb" : "";

        /// <summary>The same, for a command line given as a list of arguments.</summary>
        public static string[] ArgumentList(this MountProvider provider) => provider == MountProvider.Smb ? ["--provider", "smb"] : [];

        /// <summary>
        /// What a mount verb's command line needs added to mount through the provider where the tests have it mount
        /// (starting with a space): Dokan at <see cref="DriveLetter"/>; SMB with no mount point, which is its share's
        /// network path.
        /// </summary>
        public static string MountArguments(this MountProvider provider) => provider == MountProvider.Smb ? " --provider smb" : $" -m {DriveLetter}";

        /// <summary>
        /// The drive letter the tests' mounts through the provider take, or null when they take none. A killed mount
        /// gives its letter back a moment after its process ends, so the next mount there waits for that; a mount
        /// under no letter leaves nothing to wait for.
        /// </summary>
        public static string? LetterTaken(this MountProvider provider) => provider == MountProvider.Dokan ? DriveLetter : null;

        /// <summary>
        /// Where the exe says its mount is, from a line of its output ("Mounting complete. Mounted to: L:\"), ending in
        /// a backslash: "L:\", or "\\127.x.y.z\clonezilla-util\". Null for any other line.
        /// </summary>
        public static string? MountedAt(string? line)
        {
            const string says = "Mounting complete. Mounted to: ";

            var at = line?.IndexOf(says, StringComparison.Ordinal) ?? -1;
            if (at < 0) return null;

            return line![(at + says.Length)..].Trim().TrimEnd('\\') + "\\";
        }

        /// <summary>Whether a mount's root is a drive letter ("L:\").</summary>
        public static bool IsDriveLetter(string root) => root.Length == 3 && root[1] == ':';

        /// <summary>
        /// Whether a file's streams can be listed through the mount (FindFirstStreamW: dir /r, Get-Item -Stream *).
        /// Through Dokan they can. LibSmb answers no request for a file's stream information, so through SMB a stream
        /// opens by name but is not listed.
        /// </summary>
        public static bool ListsAlternateStreams(this MountProvider provider) => provider == MountProvider.Dokan;

        /// <summary>Whether the provider mounts on a folder. Dokan does; an SMB share is reached at its network path,
        /// or at a drive letter.</summary>
        public static bool MountsOnFolders(this MountProvider provider) => provider == MountProvider.Dokan;

        /// <summary>
        /// Whether a search pattern's '"' means what Windows means by it: a '.', or the end of the name. Win32 writes a
        /// '.' that comes before a wildcard that way, so "name.???" is searched for as name">>>. Dokan's own matcher
        /// knows it. LibSmb 0.4.0 matches '&lt;' and '&gt;' but takes '"' for itself, so over SMB such a search finds
        /// nothing.
        /// </summary>
        public static bool MatchesDosDotWildcard(this MountProvider provider) => provider == MountProvider.Dokan;

        /// <summary>
        /// The tests kill each mount. A killed SMB mount leaves this logon session connected to a server that is gone,
        /// which the next mount removes; after the last mount of a run nothing does, so the run ends by removing what
        /// its mounts left. (Only what killed mounts left: a mount still being served is not touched.)
        /// </summary>
        public static void RemoveWhatKilledSmbMountsLeft() => SmbMountProvider.RemoveWhatKilledMountsLeft();
    }
}
