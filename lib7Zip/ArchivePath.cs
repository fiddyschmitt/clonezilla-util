using System.Linq;

namespace lib7Zip
{
    /// <summary>
    /// Splits and joins paths inside an archive (<see cref="ArchiveEntry.Path"/>), which are '\'-separated and relative to
    /// the partition's root. .NET's Path methods read a leading "X:" as a drive, so a Linux file or folder whose name is a
    /// letter and a colon ("a:b:c", "c:") came apart: Path.GetFileName("a:b:c") is "b:c", and Path.Combine drops everything
    /// before it. These split only at separators.
    /// </summary>
    public static class ArchivePath
    {
        static readonly char[] Separators = ['\\', '/'];

        /// <summary>The part after the last separator: the whole path when there's none.</summary>
        public static string GetFileName(string path)
        {
            var separator = path.LastIndexOfAny(Separators);
            return separator < 0 ? path : path[(separator + 1)..];
        }

        /// <summary>The part before the last separator: "" for a path at the root.</summary>
        public static string GetDirectoryName(string path)
        {
            var separator = path.LastIndexOfAny(Separators);
            return separator < 0 ? "" : path[..separator];
        }

        /// <summary>The parts joined with '\', leaving out empty ones.</summary>
        public static string Join(params string[] parts) => string.Join('\\', parts.Where(part => part.Length > 0));
    }
}
