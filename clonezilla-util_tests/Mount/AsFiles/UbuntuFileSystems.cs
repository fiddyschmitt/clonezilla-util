using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount.AsFiles
{
    public abstract class UbuntuFileSystems(MountProvider provider) : MountTests(provider)
    {
        [TestMethod]
        public void ext4()
        {
            //default Ubuntu file system (ext4)
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-09-13-12-img_ubuntu_22.04_default_filesystem" """,
                [
                    new FileDetails(@"sda2\EFI\ubuntu\grub.cfg", "51f2a19ab5455fc3b7e2e2a0af00b9c0"),
                    new FileDetails(@"sda3\etc\fstab", "ea6ab8635f91425f7b1566a2d2f9675b"),
                ]);
        }

        [TestMethod]
        public void ext4_lvm()
        {
            //Ubuntu installed using LVM file system
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-09-13-12-img_ubuntu_22.04_lvm_filesystem" """,
                [
                    new FileDetails(@"sda2\EFI\ubuntu\grub.cfg", "3d20729047129a9315aad73359090eab"),
                    new FileDetails(@"vgubuntu-root\etc\fstab", "8aa06a520842b37790b91ebe67ccba06"),
                ]);
        }
    }

    [TestClass, DoNotParallelize] public class UbuntuFileSystems_Dokan() : UbuntuFileSystems(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class UbuntuFileSystems_Smb() : UbuntuFileSystems(MountProvider.Smb);
}
