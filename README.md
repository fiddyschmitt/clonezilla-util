# clonezilla-util
Extract individual files from a Clonezilla archive, without extracting the full archive.

## Supported formats
    Clonezilla archives
    Partclone images
    Drive images     (eg. sda.img)
    Partition images (eg. sda1.img)
    Compressed versions of the above (bzip2, GZip, LZ4, LZip, xz, Zstandard) 

## Where to download
Releases can be found over in the [releases](https://github.com/fiddyschmitt/clonezilla-util/releases) section.
<br />
<br />

## Mount a Clonezilla archive in Windows

First, install [this version](https://github.com/dokan-dev/dokany/releases/tag/v2.3.1.1000) of the Dokan Driver. This is required to create a Virtual Drive.

Now run the following command:

`clonezilla-util.exe mount --input <clonezilla folder> --mount L:\`

A virtual drive is created, containing all the files in the Clonezilla archive. (`--mount` also accepts an existing, empty folder on an NTFS volume, such as `--mount C:\mnt\backup`. Leave it out to have a free drive letter chosen for you.)

NTFS alternate data streams are served as streams, as Windows serves them: `dir /r` lists them, and `file.txt:streamname` opens one. Inside a OneDrive (or other Cloud Files) sync folder, Windows lists none of the sync platform's own `${3D0CE612-…}` streams but still opens them by name, so the mount does the same, and `list` and `extract` leave them out.

On a Linux file system, a `:` is just part of a name: `list` shows such a file, and the mount opens it by its name. `extract` skips it, since Windows can't create a file with that name (it would be a stream of another file).

Files that Windows compressed with `compact /exe` or CompactOS (WOF compression) are served decompressed. A file whose content isn't in the image at all is left out, and the log says how many were. That covers online-only cloud files (such as OneDrive's Files On-Demand) that were never downloaded, and WIMBoot files backed by an external `.wim`. `list` and `extract` leave them out too.

An NTFS partition imaged before Windows had finished with it (after a crash or a forced power-off, for example) can hold files whose last writes aren't in the image. clonezilla-util checks for them the first time it lists such a partition. They are served with zeros where their data is missing, the console says how many there are, and the log file lists them.

<div style="float:left;margin:100px 50px 50px 0" markdown="1">
<kbd>
<img src="https://user-images.githubusercontent.com/15338956/149607919-96f95a2d-c492-4e5a-91ec-a2626da77a17.png" width="800">
</kbd>
</div>

<br />
<br />
<br />

## Mount a Clonezilla archive as partition image files

First, install [this version](https://github.com/dokan-dev/dokany/releases/tag/v2.3.1.1000) of the Dokan Driver. This is required to create a Virtual Drive.

Now run the following command:

`clonezilla-util.exe mount-as-image-files --input <clonzilla folder> --mount L:\`

A virtual drive is created, containing a file for each partition:

<div style="float:left;margin:100px 50px 50px 0" markdown="1">
<kbd>
<img src="https://user-images.githubusercontent.com/15338956/149607394-31ccf24b-a215-4073-9d3c-abb82126c628.png" width="800">
</kbd>
</div>

<br />
<br />

You can open them using 7-Zip, and extract individual files:

<img src="https://i.imgur.com/enJhShq.png" width="600">

7-Zip can't open a BitLocker-encrypted partition, so one is also served as a `.vhdx` (eg. `sda3.vhdx`): the partition as a virtual disk that Windows can attach. Windows then shows it as a locked drive and asks for its password or recovery key. Once mounting completes, clonezilla-util prints the command to run from an elevated PowerShell:

`Mount-DiskImage -Access ReadOnly -ImagePath L:\sda3.vhdx`

and `Dismount-DiskImage -ImagePath L:\sda3.vhdx` detaches it when you're done. A VHDX holds up to 64 TiB; a larger partition is served as `.img` only.

<br />
<br />
<br />

# Advanced features

## Mount without Dokan, over SMB

Add `--provider smb` to `mount` or `mount-as-image-files`:

`clonezilla-util.exe mount --input <clonezilla folder> --provider smb`

clonezilla-util then serves the files itself, as a read-only SMB share. No driver is needed, and no drive letter is used: the files are at the share's network path, which is shown once it is mounted (for example `\\127.83.201.17\clonezilla-util`) and opened in Explorer.

To have a drive letter as well, ask for one: `--mount L:\`.

It needs Windows 11 24H2 or later (or Windows Server 2025). Windows keeps the standard SMB port for its own file sharing, so the share is served on another port, and earlier versions of Windows can't connect to one (`net use /TCPPORT`). When it starts, clonezilla-util says which kind of Windows it found: in green when this machine can open the share, in red when it can't. In that case, use Dokan.

By default only this machine can connect: each mount listens on a loopback address of its own (`127.x.y.z`, picked at random). `--smb-bind` takes another address, with or without a port. `--smb-bind 0.0.0.0:1445` serves other machines too, and clonezilla-util then prints the share's user name and password (made up for each run) and how to connect from Windows, Linux and macOS.

What differs from a Dokan mount:

- The files are at a network path (or on a network drive, with `--mount L:\`), not on a local drive or folder.
- An alternate data stream opens by name (`file.txt:streamname`), but `dir /r` doesn't list a file's streams.
- A search with a `.` before a wildcard, such as `dir name.*` or `dir name.???`, finds nothing. `dir name*` and `dir *.txt` work.
- A BitLocker partition's `.vhdx` can't be attached: an elevated PowerShell can't open the share.
- If clonezilla-util is killed instead of closed, `net use` keeps listing the share as disconnected. The next mount removes that entry.

<br />
<br />

## Mount raw images

Run the following command:

`clonezilla-util.exe mount --input "sda.img" --mount L:\`
<br />
<br />

## Extract partition images from Clonezilla archive (Dokan not required)

Run the following command:

`clonezilla-util.exe extract-partition-image --input <clonzilla folder> --output <folder to extract to>`

The program creates a file for each partition in the Clonezilla archive.

<div style="float:left;margin:100px 50px 50px 0" markdown="1">
<kbd>
<img src="https://i.imgur.com/KWpUL0J.png" width="800">
</kbd>
</div>

<br />
<br />

If the images are extracted to an NTFS drive, they are created as sparse. Meaning they only take up the necessary space:

<img src="https://i.imgur.com/r0sepb7.png" width="300">
<br />
<br />
<br />

## Extract individual files (Dokan not required)

Extract selected files straight to a folder, without mounting a drive:

`clonezilla-util.exe extract --input <clonezilla folder> [--output <folder>] [--include <patterns...>] [--exclude <patterns...>] [--flatten]`

- `--include` / `--exclude` take glob patterns (`*` and `?`). A pattern with no path separator matches by filename anywhere (e.g. `*.log`); a pattern with separators is scoped (e.g. `"Windows/Logs/*.log"`). If `--include` is omitted, every file is extracted; `--exclude` wins over `--include`.
- Patterns match the same path the `list` command prints (`container\partition\path`), so you can copy a line from `list` output and paste it in verbatim as an `--include`.
- `--output` is optional: if omitted, the files are written to a new folder (named after the input) in the current directory. `-p sda1 sda2` restricts to particular partitions.
- By default the directory structure is preserved; pass `--flatten` to write bare filenames into the output folder.

Examples:

```
# every .log under the Windows folder (any depth) and every .xml anywhere, into .\<archive name>\...
clonezilla-util.exe extract --input C:\backup --include "Windows/*.log" "*.xml"

# one exact file (a line copied from `list`), flattened into D:\out
clonezilla-util.exe list --input C:\backup > files.txt
clonezilla-util.exe extract --input C:\backup -o D:\out --flatten --include "my-backup\sda2\Windows\System32\config\SYSTEM"
```

# Memory use

While serving a mount, clonezilla-util caches decoded data in RAM to avoid re-decompressing the same
regions. The cache grows to use free memory and automatically shrinks when the OS or other programs need
it, so it never pushes the machine into paging.

- `--memory-reserve <MB>` — physical RAM to always leave free (default: the larger of 1 GB or 8% of RAM).
  Raise it to be gentler on other programs; lower it to give the cache more room. Env: `CLONEZILLA_MEMORY_RESERVE_MB`.
- `--cache-max <MB>` — optional hard cap on the total cache regardless of free memory. Env: `CLONEZILLA_CACHE_MAX_MB`.

# Logs

Each run writes a log to the `logs` folder beside clonezilla-util.exe, or to `%LOCALAPPDATA%\clonezilla-util\logs` if
that folder can't be written to (for example, under Program Files).

# Building from source

Two steps, in order:

1. **Build the native 7-Zip engine** (needs Visual Studio / MSVC — it is a C++ DLL, not compiled by `dotnet`):
   ```
   powershell lib7zNative\build.ps1
   ```
   Run this once, and again whenever `lib7zNative` changes. It produces a **statically-linked** `lib7zNative.dll` (no Visual C++ Redistributable needed on the target machine).
2. **Publish the app:**
   ```
   dotnet publish clonezilla-util\clonezilla-util.csproj -c Release -p:PublishProfile=FolderProfile
   ```

If you skip step 1 the build fails fast with a message telling you to run `build.ps1` — it will not silently produce an exe that is missing the native engine.

<br />

# Thanks

A special thanks to Roberto for creating [gztool](https://github.com/circulosmeos/gztool). It allows the gz files in the Clonezilla archive to be read randomly, which gz doesn't natively support.

Thanks to the [Dokan team](https://github.com/dokan-dev/dokan-dotnet). Dokan is what is used to create the virtual drive.

Thanks to Igor for [7-Zip](https://sourceforge.net/projects/sevenzip/). His versatile tool inspects the contents of the image files, which can be in many formats (eg. NTFS, FAT, etc.)

Thanks to Steven for [Clonezilla](https://github.com/stevenshiau/clonezilla), the backup tool used by millions.
