using libVFS.Folders;
using libVFS.Mounting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace libClonezilla.VFS
{
    public interface IVFS
    {
        public Folder CreateTempFolder();

        public Lazy<RootFolder> RootFolder { get; }

        /// <summary>What serves the tree: Dokan, or an SMB server.</summary>
        public IMountProvider Provider { get; }

        /// <summary>Unmounts the volume, if it was mounted, and waits (bounded) for that to finish.</summary>
        public void Unmount();
    }
}
