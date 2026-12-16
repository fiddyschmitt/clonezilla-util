using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace libVFS.Folders
{
    /// <summary>A folder that a listing of its parent leaves out, though it still opens by its exact path.</summary>
    public class UnlistedFolder : Folder
    {
        public UnlistedFolder(string name, Folder? parent) : base(name, parent)
        {
        }
    }
}
