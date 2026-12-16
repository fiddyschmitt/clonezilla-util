using CommandLine;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace clonezilla_util.CL.Verbs
{
    /// <summary>What both mount verbs take: where to mount, which partitions, and what serves the mount.</summary>
    public abstract class MountVerb : BaseVerb
    {
        [Option('m', "mount", HelpText = "Where the content will be presented: a drive letter (eg. L:\\) or, with Dokan, an existing, empty folder on an NTFS volume. If not provided, Dokan chooses a drive letter automatically, and SMB uses none: the content is at the share's network path, which is shown once it is mounted.", Required = false)]
        public string? MountPoint { get; set; }

        [Option('p', "partitions", HelpText = "The partition(s) to serve. Eg. sda1. If not provided, all partitions will be served.", Required = false)]
        public IEnumerable<string> PartitionsToMount { get; set; } = [];

        [Option("no-explorer", HelpText = "Do not open an Explorer window at the mount point once mounting completes. Explorer is shown by default; automation (e.g. the test suite) passes this to avoid opening a window per mount.", Required = false)]
        public bool NoExplorer { get; set; }

        [Option("provider", HelpText = "What serves the virtual drive: dokan (the default; needs the Dokan driver) or smb (a built-in SMB server; no driver, but opening its share on this machine needs Windows 11 24H2 or later).", Default = "dokan", Required = false)]
        public string Provider { get; set; } = "dokan";

        [Option("smb-bind", HelpText = "With --provider smb: the address, or address:port, the SMB server listens on. Eg. 0.0.0.0:1445 to serve other machines too. By default it listens on a loopback address of its own and a free port, so only this machine can connect.", Required = false)]
        public string? SmbBind { get; set; }
    }
}
