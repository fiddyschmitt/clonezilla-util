using Serilog;

namespace libVFS.Mounting
{
    /// <summary>Drive letters as mount points, which every mount provider takes.</summary>
    public static class MountPoints
    {
        /// <summary>
        /// A drive letter written L, L:, L:\ or L:/ as "L:\", the form mount points are passed around in. (A bare "L:"
        /// used to get past the live-volume probe, mount, then poll a relative path for 30 s before failing - gh review
        /// F51.) False for anything else.
        /// </summary>
        public static bool TryParseDriveLetter(string requested, out string mountPoint)
        {
            mountPoint = "";

            var trimmed = requested.Trim();
            if (trimmed.Length is >= 1 and <= 3
                && char.IsAsciiLetter(trimmed[0])
                && (trimmed.Length < 2 || trimmed[1] == ':')
                && (trimmed.Length < 3 || trimmed[2] is '\\' or '/'))
            {
                mountPoint = $"{char.ToUpperInvariant(trimmed[0])}:\\";
                return true;
            }

            return false;
        }

        /// <summary>Whether a mount point is a drive letter. Mount points are passed around normalised: a letter is
        /// always "L:\"; anything else is a folder or a UNC path.</summary>
        public static bool IsDriveLetter(string mountPoint) => mountPoint.Length == 3 && mountPoint[1] == ':' && mountPoint[2] == '\\';

        public static string GetAvailableDriveLetter(bool alphabetical = false, IEnumerable<string>? excluding = null)
        {
            var existingLetters = Directory.GetLogicalDrives();   //returns entries in the form "C:\"

            //letters that look free but must not be used - e.g. ones we already tried and found
            //squatted by a foreign volume that GetLogicalDrives doesn't see (rclone in another session)
            var excluded = new HashSet<string>(excluding ?? [], StringComparer.OrdinalIgnoreCase);

            var candidates = Enumerable.Range('A', 26);
            if (!alphabetical) candidates = candidates.Reverse();

            var availableLetter = candidates
                                    .Select(i => $"{(char)i}:\\")
                                    .FirstOrDefault(candidate =>
                                        !existingLetters.Any(existing => candidate.Equals(existing, StringComparison.OrdinalIgnoreCase))
                                        && !excluded.Contains(candidate)) ?? throw new Exception($"Could not find an available drive letter.");

            return availableLetter;
        }

        /// <summary>Waits for a mount point to answer; false when it did not within <paramref name="timeout"/> (without
        /// one, a failed mount left this spinning forever).</summary>
        public static bool WaitForFolderToExist(string folderPath, TimeSpan? timeout = null)
        {
            Log.Information($"Waiting for {folderPath} to be available.");
            var deadline = timeout == null ? (DateTime?)null : DateTime.UtcNow + timeout;
            while (true)
            {
                if (Directory.Exists(folderPath))
                {
                    return true;
                }
                if (deadline != null && DateTime.UtcNow > deadline)
                {
                    return false;
                }
                Thread.Sleep(100);
            }
        }
    }
}
