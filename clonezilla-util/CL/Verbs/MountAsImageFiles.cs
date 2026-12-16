using CommandLine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace clonezilla_util.CL.Verbs
{
    [Verb("mount-as-image-files", HelpText = "Serve the original partition images using a Virtual File System, through Dokan (which must be installed: https://dokan-dev.github.io/) or a built-in SMB server (--provider smb).")]
    public class MountAsImageFiles : MountVerb
    {
        [Option("vhdx-all", Hidden = true, HelpText = "Diagnostic: serve every partition as a .vhdx too, not only BitLocker ones, so Windows can attach it and read it with its own drivers (to compare with what the mount serves).", Required = false)]
        public bool VhdxForEveryPartition { get; set; }
    }
}
