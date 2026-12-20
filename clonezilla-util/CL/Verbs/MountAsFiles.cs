using CommandLine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace clonezilla_util.CL.Verbs
{
    [Verb("mount", HelpText = "Serve the file contents using a Virtual File System, through Dokan (which must be installed: https://dokan-dev.github.io/) or a built-in SMB server (--provider smb).")]
    public class MountAsFiles : MountVerb
    {
    }
}
