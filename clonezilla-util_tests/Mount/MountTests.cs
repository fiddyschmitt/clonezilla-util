using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount
{
    /// <summary>
    /// The base of a class of tests that mount. The tests are written once, in an abstract class that takes the mount
    /// provider, and run by a class per provider (see <see cref="MountProvider"/>): each test then mounts through its
    /// class's provider and checks the same things. A test's command line says what to mount, not where: the
    /// provider's mount point is added to it, and its paths are relative to wherever the exe then says the mount is.
    /// </summary>
    public abstract class MountTests(MountProvider provider)
    {
        /// <summary>What serves this class's mounts.</summary>
        protected MountProvider Provider { get; } = provider;

        /// <summary>Mounts with <paramref name="args"/> through the provider and checks each expected file's content.</summary>
        protected void ConfirmFilesExist(string args, IEnumerable<FileDetails> expectedFiles, TimeSpan? timeout = null)
            => TestUtility.ConfirmFilesExist(Main.ExeUnderTest, args + Provider.MountArguments(), expectedFiles, timeout);

        /// <summary>Mounts with <paramref name="args"/> through the provider and runs a check against the live mount.</summary>
        protected void WhileMounted(string args, Action<LiveMount> whileMounted, TimeSpan? timeout = null)
            => TestUtility.WhileMounted(Main.ExeUnderTest, args + Provider.MountArguments(), whileMounted, timeout);
    }
}
