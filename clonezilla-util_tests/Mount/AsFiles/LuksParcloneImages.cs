using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount.AsFiles
{
    public abstract class LuksParcloneImages(MountProvider provider) : MountTests(provider)
    {
        [TestMethod]
        public void luks_ntfs_20GB()
        {
            //20GB ntfs -> luks -> partclone -> zst
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-08-16-15-img_luks_test_20GB_ntfs\ocs_luks_esc.ntfs-ptcl-img.zst" """,
                [
                    new FileDetails(@"howdy.txt", "f521b93b9a4f632a537163f599ded439"),
                    new FileDetails(@"second_file.txt", "b1946ac92492d2347c6235b4d2611184"),
                ]);
        }

        [TestMethod]
        public void luks_ntfs_6GB()
        {
            //6GB ext4 -> luks -> partclone -> zst
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-08-16-20-img_luks_test_6GB_ext4_zst\ocs_luks_0Yy.ext4-ptcl-img.zst" """,
                [
                    new FileDetails(@"another_file.txt", "42690a6bf443aa07821ccc51e58e950c"),
                    new FileDetails(@"hello.txt", "ce55c98ac24d4c7764877fa58ab441ef"),
                ]);
        }

        [TestMethod]
        public void luks_ext4_500GB_gz()
        {
            //500 GB ext4 -> luks->partclone->gz
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-08-16-10-img_luks_test_500GB_ext4_gz\ocs_luks_OLi.ext4-ptcl-img.gz" """,
                [
                    new FileDetails(@"file1.txt", "bad9425ff652b1bd52b49720abecf0ba"),
                    new FileDetails(@"file2.txt", "0f007fde795734c616b558bc6692c06a"),
                ]);
        }

        [TestMethod]
        public void luks_ext4_500GB_zst()
        {
            //500GB ext4 -> luks->partclone->zst
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-08-16-09-img_luks_test_500GB_ext4_zst\ocs_luks_pDw.ext4-ptcl-img.zst" """,
                [
                    new FileDetails(@"file1.txt", "bad9425ff652b1bd52b49720abecf0ba"),
                    new FileDetails(@"file2.txt", "0f007fde795734c616b558bc6692c06a"),
                ]);
        }
    }

    [TestClass, DoNotParallelize] public class LuksParcloneImages_Dokan() : LuksParcloneImages(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class LuksParcloneImages_Smb() : LuksParcloneImages(MountProvider.Smb);
}
