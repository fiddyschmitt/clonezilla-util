using static clonezilla_util_tests.ErrorExits.ErrorExitTests;

namespace clonezilla_util_tests.ErrorExits
{
    // The mount verbs' part of ErrorExitTests: a mount point that cannot be used ends the run quickly, with the exit
    // code for it and a message naming the problem, whatever serves the mount.
    public abstract class MountErrorExitTests(MountProvider provider) : ExeTestBase
    {
        protected MountProvider Provider { get; } = provider;

        ExeResult RunMount(string mountPoint) =>
            RunExe(["mount", "--input", SmallDrive, "-m", mountPoint, "--no-explorer", .. Provider.ArgumentList()], maxWait: Quick);

        //--mount is validated before anything loads (gh review F51). Dokan mounts on a folder, which must exist and be
        //empty; an SMB share is at its network path, or a drive letter if one is asked for, so no folder will do.
        [TestMethod, Timeout(TimeoutMs)]
        public void MountPointFolderMissingOrNotEmpty_ExitsOne()
        {
            var work = NewTempFolder();
            try
            {
                var missing = Path.Combine(work, "missing");
                var missingResult = RunMount(missing).AssertExitCode(1, "mount at a missing folder");
                var notEmpty = Path.Combine(work, "not-empty");
                Directory.CreateDirectory(notEmpty);
                File.WriteAllText(Path.Combine(notEmpty, "occupant.txt"), "x");
                var notEmptyResult = RunMount(notEmpty).AssertExitCode(1, "mount at a non-empty folder");

                if (Provider.MountsOnFolders())
                {
                    Assert.IsTrue(missingResult.Stderr.Contains("does not exist"), $"unexpected message:{Environment.NewLine}{missingResult.LogTail()}");
                    Assert.IsTrue(notEmptyResult.Stderr.Contains("is not empty"), $"unexpected message:{Environment.NewLine}{notEmptyResult.LogTail()}");
                }
                else
                {
                    foreach (var result in new[] { missingResult, notEmptyResult })
                    {
                        Assert.IsTrue(result.Stderr.Contains("is reached at its network path"), $"unexpected message:{Environment.NewLine}{result.LogTail()}");
                        Assert.IsFalse(result.Stderr.Contains("Loading partition information"), "the image was loaded before the mount point was refused");
                    }
                }
                AssertNoStackTrace(missingResult);
                AssertNoStackTrace(notEmptyResult);
            }
            finally { TryDeleteFolder(work); }
        }

        //An existing, empty folder on NTFS is a mount point for Dokan, which serves the files under it. An SMB share
        //refuses it like any other folder, and says what will mount there.
        [TestMethod, Timeout(TimeoutMs)]
        public void MountPointEmptyFolder_MountsWithDokanOnly()
        {
            var folder = NewTempFolder();
            try
            {
                if (Provider.MountsOnFolders())
                {
                    Mount.TestUtility.WhileMounted(
                        Main.ExeUnderTest,
                        $"""mount --input "{SmallDrive}" -m "{folder}"{Provider.Arguments()}""",
                        _ => Assert.AreEqual("c3f38733914d360530455ba3b4073868", libCommon.Utility.CalculateMD5(Path.Combine(folder, "sda1", "sda1.txt")), "a file read through the folder"),
                        Quick);
                }
                else
                {
                    var result = RunMount(folder).AssertExitCode(1, "a mount at an empty folder");
                    Assert.IsTrue(result.Stderr.Contains("use Dokan to mount on a folder"), $"unexpected message:{Environment.NewLine}{result.LogTail()}");
                    AssertNoStackTrace(result);
                }
            }
            finally { TryDeleteFolder(folder); }
        }

        //A drive letter that a live volume already answers at is refused, never displaced; a letter the user chose is not
        //swapped for another. The system drive always answers, so this never mounts anything.
        [TestMethod, Timeout(TimeoutMs)]
        public void MountPointTaken_ExitsFive()
        {
            var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)!;
            var result = RunMount(systemDrive).AssertExitCode(5, $"mount at {systemDrive}");

            Assert.IsTrue(result.Stderr.Contains("already answers at this mount point"), $"unexpected message:{Environment.NewLine}{result.LogTail()}");
            AssertNoStackTrace(result);
        }
    }

    [TestClass, DoNotParallelize] public class MountErrorExitTests_Dokan() : MountErrorExitTests(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class MountErrorExitTests_Smb() : MountErrorExitTests(MountProvider.Smb);

    // What chooses the mount provider: --provider and --smb-bind are checked before anything is loaded.
    [TestClass]
    [DoNotParallelize]
    public class MountProviderOptionTests : ExeTestBase
    {
        ExeResult RunMount(params string[] options) =>
            RunExe(["mount", "--input", SmallDrive, "--no-explorer", .. options], maxWait: Quick);

        [TestMethod, Timeout(TimeoutMs)]
        public void UnknownProvider_ExitsOne()
        {
            var result = RunMount("--provider", "nfs").AssertExitCode(1, "mount --provider nfs");
            Assert.IsTrue(result.Stderr.Contains("--provider takes dokan or smb"), $"unexpected message:{Environment.NewLine}{result.LogTail()}");
            AssertNoStackTrace(result);
        }

        [TestMethod, Timeout(TimeoutMs)]
        public void SmbBindWithoutSmb_ExitsOne()
        {
            var result = RunMount("--smb-bind", "127.0.0.1:1445").AssertExitCode(1, "mount --smb-bind without --provider smb");
            Assert.IsTrue(result.Stderr.Contains("--smb-bind only applies with --provider smb"), $"unexpected message:{Environment.NewLine}{result.LogTail()}");
            AssertNoStackTrace(result);
        }

        [TestMethod, Timeout(TimeoutMs)]
        [DataRow("not-an-address")]
        [DataRow("1445")]
        [DataRow("127.0.0.1:99999")]
        public void SmbBindThatIsNoAddress_ExitsOne(string bind)
        {
            var result = RunMount("--provider", "smb", "--smb-bind", bind).AssertExitCode(1, $"mount --smb-bind {bind}");
            Assert.IsTrue(result.Stderr.Contains(bind), $"the message should name what was given:{Environment.NewLine}{result.LogTail()}");
            Assert.IsFalse(result.Stderr.Contains("Loading partition information"), "the image was loaded before the bind address was refused");
            AssertNoStackTrace(result);
        }
    }
}
