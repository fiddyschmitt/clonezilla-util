# Vendored 7-Zip source

- **Source:** https://github.com/ip7z/7zip (shallow clone of the default branch)
- **Version:** 26.01 (see `vendor/7zip/C/7zVersion.h`)
- **Vendored:** 2026-06-19

## What this is

`lib7zNative` wraps 7-Zip's own `UI/Common` open/extract orchestration
(`OpenArchive.cpp` / `CArchiveLink` + `LoadCodecs.cpp` / `CCodecs`) behind the C ABI in
`include/lib7znative.h`. This is the layer that gives 7zFM its **automatic format detection** and
recursive **"open inside"** - it is NOT part of `7z.dll`.

The actual format handlers + codecs are loaded at runtime from the **bundled `7z.dll`**
(`ext/7-Zip/win-x64/7z.dll`); they are not vendored or statically linked here.

## Scope: recursive "open inside" is intentionally NOT exposed

`CArchiveLink` is capable of recursively opening a nested archive (e.g. a `.zip` stored *inside* a
partition) as a sub-tree. We deliberately do **not** surface that in the VFS, and this is **not a
regression**: the previous 7zFM-based path used 7zFM only as an extraction engine and got its file
list from `7z.exe l`, which also lists a single archive level - a nested archive showed up as a plain
*file*, never an expanded folder. The native engine matches that exactly: `SevenZip_GetItem*`
enumerate one filesystem level, so we are at parity with the old behaviour.

True open-inside (nested archive files appearing as browsable folders) would be a *new* feature: it
needs nested path/index addressing in the C ABI, extract-then-reopen for filesystem-handler children
(no `IInArchiveGetStream`), and lazy per-navigation expansion in the Dokan VFS. It's a cleanly
separable follow-up if ever wanted - the current engine is the right foundation for it.

## Re-snapshotting a newer 7-Zip release

1. Re-clone the desired tag into `vendor/7zip` (shallow is fine); delete the nested `.git`.
2. Rebuild - `build.ps1` lists exactly which 7-Zip `.cpp` files are compiled. If 7-Zip moved /
   renamed files or added dependencies, adjust the source list until it links.
   - Besides the UI/Common layer, the shim compiles 7-Zip's XPRESS and LZX decoders
     (`Compress/XpressDecoder.cpp`, `Compress/LzxDecoder.cpp`) to read WOF-compressed NTFS files, since 7z.dll
     doesn't export them as codecs. Check that `shim.cpp`'s `CWofInStream` still matches their entry points
     (`NCompress::NXpress::Decode_WithExceedWrite`, and `NCompress::NLzx::CDecoder` in WIM mode), as 7-Zip's WIM
     handler (`Archive/Wim/WimIn.cpp`, `CUnpacker::UnpackChunk`) uses them.
   - `shim.cpp` reads a WOF file's reparse point from the MFT itself when 7-Zip's NTFS handler loses it (see
     `ReadReparseFromMft`). If a newer `NtfsHandler.cpp` keeps a file's reparse point when it merges in the file's
     extension records (`CMftRec::MoveAttrsFrom`), that fallback simply stops being needed.
   - `shim.cpp` tells online-only cloud files apart by FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS, which it reads from the
     file's `$STANDARD_INFORMATION` in the MFT (see `IsContentNotLocal`), because `NtfsHandler.cpp`'s `kpidAttrib`
     masks it off (`attrib &= 0xFFFF`). It relies on `kpidAttrib` still reporting FILE_ATTRIBUTE_REPARSE_POINT, and on
     the handler's format name being "NTFS".
   - When the NTFS handler's `GetStream` refuses a stream with `S_FALSE`, `shim.cpp` assembles it from the MFT the way
     NTFS does, from the file's base record and the extension records its `$ATTRIBUTE_LIST` names (see
     `OpenStreamFromMft`). The handler instead merges every in-use record naming the file as its base (the loop before
     `ParseDataNames` in `CHandler::Open`), which fails on a volume imaged before Windows replayed its journal. The
     fallback relies on `kpidINode` being the file's MFT record number, for its alternate streams too; on `kpidName`
     being an alternate stream's name; and on `kpidClusterSize`. If a newer handler follows the `$ATTRIBUTE_LIST`, the
     fallback simply stops being needed.
   - `SevenZip_GetItem` reports each item's `kpidINode` (`SevenZipItemInfo.inode`). For an NTFS volume that wasn't
     cleanly shut down, `NtfsMissingData` (libClonezilla) finds the files whose data isn't all in the image from the MFT,
     and matches them to items by that number, so it relies on it being the MFT record number here too.
3. Update the Version/date above.
4. Re-run `clonezilla-util_tests` (ground-truth MD5s) before shipping.

## Licensing

7-Zip is GNU LGPL (+ "unRAR license restriction" for RAR code, + BSD for some code). We **exclude the
RAR handler**, so the unRAR restriction does not apply. Because 7-Zip source is compiled into
`lib7zNative.dll`, that DLL is an LGPL derivative: ship 7-Zip's `License.txt` + notices alongside it,
keep its source available, and keep `7z.dll` as an unmodified LGPL dynamic dependency. See
`vendor/7zip/DOC/License.txt`.

## Note

Only the files referenced by `build.ps1` are compiled; the rest of the clone is unused and may be
pruned. Keeping the full tree makes re-snapshotting trivial.
