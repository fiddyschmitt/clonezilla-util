using libClonezilla.Extractors;
using static clonezilla_util_tests.Ntfs.NtfsFeaturesImageTests;

namespace clonezilla_util_tests.Ntfs
{
    /// <summary>
    /// The mount's part of <see cref="NtfsFeaturesImageTests"/>: what programs read through the mounted NTFS features
    /// image is what Windows read from the disk before it was imaged, whatever serves the mount.
    /// </summary>
    public abstract class NtfsFeaturesImageMountTests(MountProvider provider) : Mount.MountTests(provider)
    {
        //Each file reads back as Windows read it, at its size; each stream reads back the same, and is listed (dir /r)
        //where the provider lists streams; online-only placeholders aren't there; WOF's own stream stays hidden. ext4
        //names with ':' open by their literal names.
        [TestMethod, Timeout(TimeoutMs)]
        public void Mount_ReadsWhatWindowsReads()
        {
            WhileMounted(
                $"""mount --input "{Image}" """,
                mount =>
                {
                    foreach (var volume in NtfsVolumes)
                    {
                        var root = mount.PathTo(volume);
                        foreach (var item in Expected(volume))
                        {
                            var path = item.Path.Length == 0 ? root : Path.Combine(root, item.Path);
                            if (item.Hidden)
                            {
                                Assert.IsFalse(File.Exists(path) || Directory.Exists(path), $"{path}: an online-only placeholder is served");
                                continue;
                            }

                            if (item.IsFolder)
                            {
                                Assert.IsTrue(Directory.Exists(path), $"{path}: folder missing");
                            }
                            else
                            {
                                Assert.AreEqual(item.Size, new FileInfo(path).Length, $"{path}: size");
                                Assert.AreEqual(item.ExpectedSha256, Sha256(path), $"{path}: content");
                            }

                            if (Provider.ListsAlternateStreams())
                            {
                                var streams = FindStreams(path);
                                var expectedNames = (item.Streams ?? []).Select(stream => $":{stream.Name}:$DATA").ToList();
                                if (!item.IsFolder) expectedNames.Add("::$DATA");
                                CollectionAssert.AreEquivalent(expectedNames, streams.Keys.ToList(), $"{path}: the streams dir /r lists");
                                foreach (var stream in item.Streams ?? [])
                                {
                                    Assert.AreEqual(stream.Size, streams[$":{stream.Name}:$DATA"], $"{path}:{stream.Name}: listed size");
                                }
                            }

                            //listed or not, each stream opens by name and reads back as Windows read it
                            foreach (var stream in item.Streams ?? [])
                            {
                                Assert.AreEqual(stream.Size, new FileInfo($"{path}:{stream.Name}").Length, $"{path}:{stream.Name}: size");
                                Assert.AreEqual(stream.Sha256, Sha256($"{path}:{stream.Name}"), $"{path}:{stream.Name}: content");
                            }
                        }
                    }

                    foreach (var (path, sha256) in ExpectedExt4())
                    {
                        Assert.AreEqual(sha256, Sha256(mount.PathTo($@"sda4\{path}")), $"sda4: {path}");
                    }

                    //Windows lists none of the Cloud Files platform's streams inside a sync root (checked above: the
                    //manifest has none), but a program can still open one by name
                    Assert.IsTrue(File.ReadAllBytes(mount.PathTo($@"sda2\cloud:{CloudFilesStreams.SyncRootIdentity}")).Length > 0,
                        "the sync root's identity stream doesn't open by name");

                    //every name of a WOF file, counted by algorithm in the order of lib7Zip's WofAlgorithm
                    var log = string.Join("\n", mount.Output);
                    foreach (var volume in NtfsVolumes)
                    {
                        var counts = Expected(volume).Where(item => item.Wof != null)
                                         .GroupBy(item => Array.IndexOf(WofOrder, item.Wof))
                                         .OrderBy(group => group.Key)
                                         .Select(group => $"{group.Count():N0} {WofNames[group.Key]}");
                        StringAssert.Contains(log, $"(WOF-compressed, served decompressed: {string.Join(", ", counts)})", $"{volume}: WOF counts");
                    }
                });
        }
    }

    [TestClass, DoNotParallelize] public class NtfsFeaturesImageMountTests_Dokan() : NtfsFeaturesImageMountTests(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class NtfsFeaturesImageMountTests_Smb() : NtfsFeaturesImageMountTests(MountProvider.Smb);
}
