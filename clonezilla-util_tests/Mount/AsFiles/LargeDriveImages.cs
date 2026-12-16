using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount.AsFiles
{
    public abstract class LargeDriveImages(MountProvider provider) : MountTests(provider)
    {
        [TestMethod]
        public void bzip2()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda.img.bz2" """,
                [
                    new FileDetails(@"partition0\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e"),
                    new FileDetails(@"partition1\Windows\INF\cpu.inf", "b724a9d3590bab87235fe1de985e748c"),
                ]);
        }

        [TestMethod]
        public void gz()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda.img.gz" """,
                [
                    new FileDetails(@"partition0\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e"),
                    new FileDetails(@"partition1\Windows\INF\cpu.inf", "b724a9d3590bab87235fe1de985e748c"),
                ]);
        }

        [TestMethod]
        public void Raw()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda.img" """,
                [
                    new FileDetails(@"partition0\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e"),
                    new FileDetails(@"partition1\Windows\INF\cpu.inf", "b724a9d3590bab87235fe1de985e748c"),
                ]);
        }

        [TestMethod]
        public void xz()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda.img.xz" """,
                [
                    new FileDetails(@"partition0\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e"),
                    new FileDetails(@"partition1\Windows\INF\cpu.inf", "b724a9d3590bab87235fe1de985e748c"),
                ]);
        }

        [TestMethod]
        public void zst()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda.img.zst" """,
                [
                    new FileDetails(@"partition0\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e"),
                    new FileDetails(@"partition1\Windows\INF\cpu.inf", "b724a9d3590bab87235fe1de985e748c"),
                ]);
        }
    }

    [TestClass, DoNotParallelize] public class LargeDriveImages_Dokan() : LargeDriveImages(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class LargeDriveImages_Smb() : LargeDriveImages(MountProvider.Smb);
}
