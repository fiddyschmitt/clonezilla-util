using lib7Zip;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace libClonezilla.Extractors
{
    public interface IExtractor
    {
        Stream Extract(string path);

        /// <summary>
        /// As <see cref="Extract(string)"/>, for an entry whose data isn't all in the image when
        /// <paramref name="missingData"/> is set (<see cref="ArchiveEntry.MissingData"/>): a part that can't be decoded,
        /// because its compressed data isn't in the image, reads as zeros rather than failing the read.
        /// </summary>
        Stream Extract(string path, bool missingData) => Extract(path);
    }
}
