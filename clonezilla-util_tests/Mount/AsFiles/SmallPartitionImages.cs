using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount.AsFiles
{
    public abstract class SmallPartitionImages(MountProvider provider) : MountTests(provider)
    {
        [TestMethod]
        public void Bzip2()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.bz2" """,
                [
                                new FileDetails(@"Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e"),
                ]);
        }

        [TestMethod]
        public void gz()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.gz" """,
                [
                                new FileDetails(@"Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e")
                ]);

        }

        [TestMethod]
        public void Raw()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img" """,
                [
                                new FileDetails(@"Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e")
                ]);
        }

        [TestMethod]
        public void xz()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.xz" """,
                [
                    new FileDetails(@"Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e")
                ]);
        }

        [TestMethod]
        public void zst()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.zst" """,
                [
                    new FileDetails(@"Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e")
                ]);
        }
    }

    [TestClass, DoNotParallelize] public class SmallPartitionImages_Dokan() : SmallPartitionImages(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class SmallPartitionImages_Smb() : SmallPartitionImages(MountProvider.Smb);
}
