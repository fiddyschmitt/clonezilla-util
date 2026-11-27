// shim.cpp - implements the lib7znative.h C ABI on top of 7-Zip's UI/Common
// orchestration (CCodecs + CArchiveLink). This is the layer that gives 7zFM its
// automatic format detection and recursive "open inside"; the actual handlers/codecs
// are loaded at runtime from the bundled 7z.dll via CCodecs::LoadDll.
//
// Callback/COM patterns are modelled on the official sample CPP/7zip/UI/Client7z/Client7z.cpp.

#define LIB7ZNATIVE_EXPORTS
#include "../include/lib7znative.h"

#include <cstdio>
#include <new>
#include <atomic>
#include <mutex>
#include <unordered_map>
#define DIAG(...) do { fprintf(stderr, "[lib7zNative] " __VA_ARGS__); fputc('\n', stderr); fflush(stderr); } while (0)

// Every export is a C ABI boundary into .NET. A C++ exception escaping one (7-Zip can throw - notably
// std::bad_alloc, and this tool runs close to its memory limit by design) would unwind into the managed
// caller and take the whole process down. So each export body sits inside SHIM_TRY/SHIM_CATCH, which
// turns any exception into an HRESULT the host already handles (gh review F13).
#define SHIM_TRY try {
#define SHIM_CATCH(where) \
  } \
  catch (const std::bad_alloc &) { DIAG("%s: out of memory", where); return E_OUTOFMEMORY; } \
  catch (...) { DIAG("%s: unexpected C++ exception", where); return E_FAIL; }

#include "Common/MyWindows.h"
#include "Common/MyInitGuid.h"      // defines the IID_* GUIDs - include exactly once per module
#include "Common/MyCom.h"
#include "Common/MyString.h"
#include "Common/StringConvert.h"

#include "Windows/PropVariant.h"
#include "Windows/PropVariantConv.h"

#include "7zip/Archive/IArchive.h"
#include "7zip/UI/Common/LoadCodecs.h"
#include "7zip/UI/Common/OpenArchive.h"
// Defines the folder/agent IIDs (IID_IFolderArchiveExtractCallback2, IID_IGetProp,
// IID_IFolderExtractToStreamCallback) that ArchiveExtractCallback.cpp references - this header,
// compiled in the same TU as MyInitGuid.h, emits those GUIDs.
#include "7zip/UI/Common/IFileExtractCallback.h"

#include "Common/MyBuffer.h"
#include "Common/AutoPtr.h"
#include "7zip/Common/StreamUtils.h"
#include "7zip/Compress/XpressDecoder.h"
#include "7zip/Compress/LzxDecoder.h"

using namespace NWindows;

// Referenced by NWindows::NDLL::GetModuleDirPrefix() (see Client7z.cpp).
#ifdef _WIN32
extern HINSTANCE g_hInstance;
HINSTANCE g_hInstance = NULL;
#endif

// ----------------------------------------------------------------------------
// Input stream: bridges 7-Zip IInStream -> host read/seek callbacks
// ----------------------------------------------------------------------------
class CCallbackInStream Z7_final :
  public IInStream,
  public CMyUnknownImp
{
  Z7_IFACES_IMP_UNK_2(ISequentialInStream, IInStream)
public:
  SevenZipReadFn ReadFn;
  SevenZipSeekFn SeekFn;
  void *Ctx;
};

Z7_COM7F_IMF(CCallbackInStream::Read(void *data, UInt32 size, UInt32 *processedSize))
{
  UInt32 processed = 0;
  const HRESULT hr = (HRESULT)ReadFn(Ctx, data, size, &processed);
  if (processedSize)
    *processedSize = processed;
  return hr;
}

Z7_COM7F_IMF(CCallbackInStream::Seek(Int64 offset, UInt32 seekOrigin, UInt64 *newPosition))
{
  UInt64 newPos = 0;
  const HRESULT hr = (HRESULT)SeekFn(Ctx, offset, seekOrigin, &newPos);
  if (newPosition)
    *newPosition = newPos;
  return hr;
}

// ----------------------------------------------------------------------------
// Opaque handle
// ----------------------------------------------------------------------------
// What a file's reparse point says about WOF (see GetWofInfo)
struct CWofReparse
{
  uint8_t State;          // SEVENZIP_WOF_*
  UInt32 Algorithm;       // valid if State == SEVENZIP_WOF_DECOMPRESSED
};

// A data stream as NTFS assembles it, from the file's base record and the extension records its $ATTRIBUTE_LIST names
// (see OpenStreamFromMft): its runs of clusters, or its value if it's resident.
struct CClusterRun
{
  UInt64 Vcn;
  UInt64 Len;
  Int64 Lcn;              // -1: a sparse run (zeros)
};

struct CMftStreamLayout
{
  bool Ok;                // false: the stream couldn't be assembled
  bool IsResident;
  CRecordVector<CClusterRun> Runs;   // in VCN order, from VCN 0, covering the allocated size
  CByteBuffer Resident;
  UInt64 Size;
  UInt64 InitializedSize;
  CMftStreamLayout(): Ok(false), IsResident(false), Size(0), InitializedSize(0) {}
};

struct ShimArchive
{
  CCodecs *codecs;
  CMyComPtr<IInStream> inStream;
  CArchiveLink link;

  // The reparse points of WOF files that 7-Zip's NTFS handler doesn't report, read from the MFT (ReadReparseFromMft),
  // by MFT record number. A host lends a handle to one thread at a time; the lock is cheap insurance.
  std::mutex mftLock;
  int mftItem;              // the $MFT's own item (MFT record 0); -1 if none, -2 if not looked up yet
  UInt32 mftRecordSize;
  std::unordered_map<UInt32, CWofReparse> wofFromMft;
  bool mftScanned;          // ScanMftForWofReparse has run (it runs at most once)
  // Whether a file's content isn't on the volume (IsContentNotLocal), by MFT record number: read once for a file with
  // several hard-link names.
  std::unordered_map<UInt32, bool> notLocalFromMft;
  int isNtfs;               // the opened file system is NTFS: 1 or 0; -1 if not looked up yet
  // Streams 7-Zip refused, as NTFS assembles them (OpenStreamFromMft), by item index: a host re-opens an item's stream
  // for every read.
  std::unordered_map<UInt32, CMftStreamLayout> streamsFromMft;

  ShimArchive(): codecs(NULL), mftItem(-2), mftRecordSize(0), mftScanned(false), isNtfs(-1) {}
  ~ShimArchive()
  {
    link.Release();
    inStream.Release();
    if (codecs)
    {
      codecs->CloseLibs();           // break the CCodecs<->Libs reference loop (see CCodecs::CReleaser)
      ICompressCodecsInfo *unk = codecs;
      unk->Release();
    }
  }
};

static FString WCharToFString(const wchar_t *s) { return us2fs(UString(s)); }

static void DeleteQuietly(ShimArchive *arc)
{
  try { delete arc; } catch (...) {}
}

static int64_t FileTimeToInt64(const FILETIME &ft)
{
  return ((int64_t)ft.dwHighDateTime << 32) | (int64_t)ft.dwLowDateTime;
}

static bool GetItemUInt64(IInArchive *a, UInt32 index, PROPID propID, UInt64 &value)
{
  NCOM::CPropVariant prop;
  value = 0;
  return a->GetProperty(index, propID, &prop) == S_OK && ConvertPropVariantToUInt64(prop, value);
}

static bool IsItemAltStream(IInArchive *a, UInt32 index)
{
  NCOM::CPropVariant prop;
  return a->GetProperty(index, kpidIsAltStream, &prop) == S_OK && prop.vt == VT_BOOL && prop.boolVal != VARIANT_FALSE;
}

// ----------------------------------------------------------------------------
// WOF-compressed files ("compact /exe", CompactOS)
// ----------------------------------------------------------------------------
// WOF, the Windows Overlay Filter, keeps a compressed file's content outside the file's unnamed $DATA stream, which it
// leaves sparse (all zeros) at the file's full size. The file's reparse point (IO_REPARSE_TAG_WOF) names a provider:
//  - FILE (2): the content is in the file's own named stream "WofCompressedData", compressed with the algorithm the
//    reparse point names. On a live system the WOF filter decompresses it on read and hides that stream.
//  - WIM (1, WIMBoot): the content is in an external .wim file, so it isn't in this file system at all.
// 7z.dll's NTFS handler doesn't know WOF and serves the sparse zeros, so the shim does the WOF filter's job.
//
// The reparse data (the $REPARSE_POINT attribute, as 7-Zip's kpidNtReparse returns it):
//   +0  UInt32 ReparseTag (0x80000017)   +4 UInt16 ReparseDataLength   +6 UInt16 Reserved
//   +8  WOF_EXTERNAL_INFO               { UInt32 Version (1); UInt32 Provider }
//   +16 FILE_PROVIDER_EXTERNAL_INFO_V1  { UInt32 Version (1); UInt32 Algorithm }   (FILE provider only)
//
// WofCompressedData has the layout of a chunked WIM resource:
//  - The file is cut into chunks of the algorithm's chunk size, each compressed on its own; the last chunk holds the rest.
//  - The stream starts with a chunk table: for each chunk but the first, its start offset relative to the table's end
//    (the first starts at 0). Entries are 4 bytes, or 8 when the file is 4 GiB or more.
//  - A chunk runs to the next chunk's start, the last one to the end of the stream. A chunk whose compressed size equals
//    its uncompressed size is stored raw.
// XPRESS is XPRESS Huffman (MS-XCA "LZ77+Huffman"). LZX is the WIM variant (a 32 KiB window and E8 translation size
// 12000000), which 7-Zip's LZX decoder implements in WIM mode. Both decoders are the ones 7-Zip's WIM handler uses, and
// the chunk handling below follows its CUnpacker::UnpackChunk.

static const UInt32 kReparseTag_Wof = 0x80000017;     // IO_REPARSE_TAG_WOF
static const UInt32 kWofProvider_Wim = 1;             // WOF_PROVIDER_WIM
static const UInt32 kWofProvider_File = 2;            // WOF_PROVIDER_FILE
static const wchar_t * const kWofBackingStreamName = L"WofCompressedData";

// log2 of the algorithm's chunk size, or 0 for an algorithm we don't know
static unsigned WofChunkSizeBits(UInt32 algorithm)
{
  switch (algorithm)
  {
    case SEVENZIP_WOF_XPRESS4K:  return 12;
    case SEVENZIP_WOF_LZX:       return 15;
    case SEVENZIP_WOF_XPRESS8K:  return 13;
    case SEVENZIP_WOF_XPRESS16K: return 14;
    default: return 0;
  }
}

// The item of the file's "WofCompressedData" stream, or -1. The NTFS handler lists a file's alternate streams as the
// items straight after the file's own item (a set for each hard-link name), each with the file as its kAltStream parent.
static int FindWofBackingStream(IInArchive *a, IArchiveGetRawProps *raw, UInt32 index)
{
  UInt32 numItems = 0;
  if (a->GetNumberOfItems(&numItems) != S_OK)
    return -1;
  for (UInt32 i = index + 1; i < numItems; i++)
  {
    UInt32 parent = 0, parentType = 0;
    if (raw->GetParent(i, &parent, &parentType) != S_OK || parentType != NParentType::kAltStream || parent != index)
      break;
    const void *name = NULL;
    UInt32 nameSize = 0, nameType = 0;
    if (raw->GetRawProp(i, kpidName, &name, &nameSize, &nameType) == S_OK && name
        && nameType == PROP_DATA_TYPE_wchar_t_PTR_Z_LE
        && MyStringCompareNoCase((const wchar_t *)name, kWofBackingStreamName) == 0)
      return (int)i;
  }
  return -1;
}

struct CWofInfo
{
  uint8_t State;          // SEVENZIP_WOF_*
  UInt32 Algorithm;       // valid if State == SEVENZIP_WOF_DECOMPRESSED
  UInt32 BackingIndex;    // the WofCompressedData item; valid if State == SEVENZIP_WOF_DECOMPRESSED
};

// Parses a reparse point, as kpidNtReparse returns it, for what it says about WOF.
static CWofReparse ParseWofReparse(const Byte *p, size_t size)
{
  CWofReparse r = { SEVENZIP_WOF_NONE, 0 };
  if (size < 8 || GetUi32(p) != kReparseTag_Wof)
    return r;
  // It IS a WOF file from here on: anything that stops us decoding it must keep it from being served as the sparse
  // zeros of its unnamed stream.
  r.State = SEVENZIP_WOF_UNSUPPORTED;
  const UInt32 dataLen = GetUi16(p + 4);
  if (size < 16 || dataLen < 8 || GetUi32(p + 8) != 1)          // WOF_EXTERNAL_INFO.Version
    return r;
  const UInt32 provider = GetUi32(p + 12);
  if (provider == kWofProvider_Wim)
  {
    r.State = SEVENZIP_WOF_EXTERNAL;
    return r;
  }
  if (provider != kWofProvider_File || size < 24 || dataLen < 16 || GetUi32(p + 16) != 1)   // FILE_PROVIDER_EXTERNAL_INFO_V1.Version
    return r;
  const UInt32 algorithm = GetUi32(p + 20);
  if (WofChunkSizeBits(algorithm) == 0)
    return r;
  r.Algorithm = algorithm;
  r.State = SEVENZIP_WOF_DECOMPRESSED;
  return r;
}

// ---- Reading a reparse point from the MFT ----
// 7-Zip's NTFS handler keeps only a file's base MFT record's attributes, apart from the data streams and names it
// merges in from the file's extension records (CMftRec::MoveAttrsFrom). NTFS moves attributes out to extension
// records, listed in the base record's $ATTRIBUTE_LIST, when they don't fit in it - e.g. a file with several hard-link
// names, as WinSxS files have. A $REPARSE_POINT moved out like that is lost to 7-Zip, which then reports no reparse
// point at all - for 38% of the WOF files of one CompactOS install. So for a file with a WofCompressedData stream but
// no reparse point, the shim reads the reparse point from the MFT itself, through the $MFT's own item stream.

static const UInt32 kMftRecordMagic = 0x454C4946;     // "FILE"
static const UInt32 kAttrType_AttributeList = 0x20;
static const UInt32 kAttrType_ReparsePoint = 0xC0;
static const UInt32 kAttrType_End = 0xFFFFFFFF;
static const UInt64 kMftRefRecordMask = ((UInt64)1 << 48) - 1;

// Checks an MFT record and undoes its update-sequence fixups (as CMftRec::Parse does).
static bool ApplyMftFixups(Byte *rec, UInt32 recordSize)
{
  if (GetUi32(rec) != kMftRecordMagic)
    return false;
  const UInt32 usaOffset = GetUi16(rec + 4);
  const UInt32 usaCount = GetUi16(rec + 6);
  if (usaCount < 2 || (usaOffset & 1) != 0 || usaOffset + usaCount * 2 > recordSize)
    return false;
  const UInt32 numSectors = usaCount - 1;
  if (recordSize % numSectors != 0)
    return false;
  const UInt32 sectorSize = recordSize / numSectors;
  const UInt16 usn = GetUi16(rec + usaOffset);
  for (UInt32 i = 1; i < usaCount; i++)
  {
    Byte *p = rec + i * sectorSize - 2;
    if (GetUi16(p) != usn)
      return false;
    SetUi16(p, GetUi16(rec + usaOffset + i * 2))
  }
  return true;
}

// Reads MFT record 'recNum' into 'rec' and undoes its fixups.
static bool ReadMftRecord(IInStream *mft, UInt32 recordSize, UInt64 recNum, Byte *rec)
{
  return InStream_SeekSet(mft, recNum * recordSize) == S_OK
      && ReadStream_FALSE(mft, rec, recordSize) == S_OK
      && ApplyMftFixups(rec, recordSize);
}

enum EFindAttr { kAttr_Found, kAttr_NotFound, kAttr_NonResident, kAttr_Bad };

// Where a non-resident attribute's value is: its data size and its mapping pairs (runs of clusters)
struct CNonResidentAttr
{
  UInt64 LowestVcn;
  UInt64 DataSize;
  CByteBuffer MappingPairs;
  CNonResidentAttr(): LowestVcn(0), DataSize(0) {}
};

// Finds the record's first attribute of 'type' and copies its value if it's resident, or (if nonResident is given)
// where its value is if it isn't.
static EFindAttr FindResidentAttr(const Byte *rec, UInt32 recordSize, UInt32 type, CByteBuffer &value,
    CNonResidentAttr *nonResident = NULL)
{
  UInt32 used = GetUi32(rec + 0x18);
  if (used > recordSize)
    used = recordSize;
  UInt32 pos = GetUi16(rec + 0x14);
  while (pos + 8 <= used)
  {
    const Byte *attr = rec + pos;
    const UInt32 attrType = GetUi32(attr);
    if (attrType == kAttrType_End)
      break;
    const UInt32 len = GetUi32(attr + 4);
    if (len < 0x18 || (len & 7) != 0 || len > used - pos)
      return kAttr_Bad;
    if (attrType == type)
    {
      if (attr[8] != 0)
      {
        // non-resident header: +0x10 lowest VCN, +0x20 mapping-pairs offset, +0x30 data size
        if (nonResident)
        {
          if (len < 0x40)   // (before reading the header: a short attribute may end at the end of the record)
            return kAttr_Bad;
          const UInt32 pairsOffset = GetUi16(attr + 0x20);
          if (pairsOffset < 0x40 || pairsOffset > len)
            return kAttr_Bad;
          nonResident->LowestVcn = GetUi64(attr + 0x10);
          nonResident->DataSize = GetUi64(attr + 0x30);
          nonResident->MappingPairs.CopyFrom(attr + pairsOffset, len - pairsOffset);
        }
        return kAttr_NonResident;
      }
      const UInt32 valueLen = GetUi32(attr + 0x10);
      const UInt32 valueOffset = GetUi16(attr + 0x14);
      if (valueOffset > len || valueLen > len - valueOffset)
        return kAttr_Bad;
      value.CopyFrom(attr + valueOffset, valueLen);
      return kAttr_Found;
    }
    pos += len;
  }
  return kAttr_NotFound;
}

// Opens an item's data as a seekable stream (IInArchiveGetStream).
static bool OpenItemInStream(IInArchive *a, UInt32 index, CMyComPtr<IInStream> &stream)
{
  CMyComPtr<IInArchiveGetStream> getStream;
  a->QueryInterface(IID_IInArchiveGetStream, (void **)&getStream);
  if (!getStream)
    return false;
  CMyComPtr<ISequentialInStream> seq;
  if (getStream->GetStream(index, &seq) != S_OK || !seq)
    return false;
  seq.QueryInterface(IID_IInStream, &stream);
  return stream != NULL;
}

// Reads a non-resident attribute's value (an $ATTRIBUTE_LIST too big for its record) from the volume's clusters. That
// takes the volume itself, which the shim has only when the file system is the archive opened straight on the host's
// stream (as it is for a partition image).
static bool ReadNonResidentValue(ShimArchive *arc, const CNonResidentAttr &attr, CByteBuffer &value)
{
  if (attr.LowestVcn != 0 || attr.DataSize > ((UInt64)1 << 24) || arc->link.Arcs.Size() != 1)
    return false;
  const Int64 volumeOffset = arc->link.Arcs[0].GetGlobalOffset();
  NCOM::CPropVariant prop;
  if (volumeOffset < 0 || arc->link.GetArchive()->GetArchiveProperty(kpidClusterSize, &prop) != S_OK || prop.vt != VT_UI4)
    return false;
  const UInt32 clusterSize = prop.ulVal;
  if (clusterSize < 512 || (clusterSize & (clusterSize - 1)) != 0)
    return false;

  value.Alloc((size_t)attr.DataSize);
  const Byte *p = attr.MappingPairs;
  const size_t n = attr.MappingPairs.Size();
  size_t pos = 0;
  UInt64 done = 0;
  Int64 lcn = 0;
  while (done < attr.DataSize)
  {
    // a run: a header byte (low nibble: the length's size, high nibble: the LCN delta's size), the run's length in
    // clusters, then its first cluster as a signed delta from the previous run's
    if (pos >= n || p[pos] == 0)
      return false;
    const unsigned lenBytes = p[pos] & 0xF, deltaBytes = p[pos] >> 4;
    pos++;
    if (lenBytes == 0 || lenBytes > 8 || deltaBytes == 0 || deltaBytes > 8 || lenBytes + deltaBytes > n - pos)
      return false;   // (a sparse run - no delta - can't occur in an attribute list)
    UInt64 runLen = 0;
    for (unsigned i = 0; i < lenBytes; i++)
      runLen |= (UInt64)p[pos + i] << (8 * i);
    pos += lenBytes;
    UInt64 delta = 0;
    for (unsigned i = 0; i < deltaBytes; i++)
      delta |= (UInt64)p[pos + i] << (8 * i);
    if (deltaBytes < 8 && (p[pos + deltaBytes - 1] & 0x80) != 0)
      delta |= ~(UInt64)0 << (8 * deltaBytes);   // sign-extend
    pos += deltaBytes;
    lcn += (Int64)delta;
    if (lcn < 0 || runLen == 0 || runLen > ((UInt64)1 << 40))
      return false;
    UInt64 bytes = runLen * clusterSize;
    if (bytes > attr.DataSize - done)
      bytes = attr.DataSize - done;
    if (InStream_SeekSet(arc->inStream, (UInt64)volumeOffset + (UInt64)lcn * clusterSize) != S_OK
        || ReadStream_FALSE(arc->inStream, (Byte *)value + (size_t)done, (size_t)bytes) != S_OK)
      return false;
    done += bytes;
  }
  return true;
}

// Opens the $MFT's own item stream, finding the $MFT's item and the MFT record size the first time. Called with
// arc->mftLock held, and only while no other item stream of the handle is open.
static bool OpenMft(ShimArchive *arc, CMyComPtr<IInStream> &mft, const char *&why)
{
  IInArchive *a = arc->link.GetArchive();
  if (arc->mftItem == -2)
  {
    arc->mftItem = -1;
    UInt32 numItems = 0;
    if (a->GetNumberOfItems(&numItems) == S_OK)
      for (UInt32 i = 0; i < numItems && i < 64; i++)   // the system files come first, in record order
      {
        UInt64 inode = 0;
        bool isDir = false;
        Archive_IsItem_Dir(a, i, isDir);
        if (GetItemUInt64(a, i, kpidINode, inode) && inode == 0 && !isDir && !IsItemAltStream(a, i))
        {
          arc->mftItem = (int)i;
          break;
        }
      }
    NCOM::CPropVariant prop;
    if (a->GetArchiveProperty(kpidUserDefined, &prop) == S_OK && prop.vt == VT_UI4)   // the NTFS handler's "MFT Record Size"
      arc->mftRecordSize = prop.ulVal;
  }
  const UInt32 recordSize = arc->mftRecordSize;
  if (arc->mftItem < 0 || recordSize < 256 || recordSize > ((UInt32)1 << 16) || (recordSize & (recordSize - 1)) != 0)
  {
    why = "no $MFT item, or no MFT record size";
    return false;
  }
  if (!OpenItemInStream(a, (UInt32)arc->mftItem, mft))
  {
    why = "the $MFT can't be opened";
    return false;
  }
  return true;
}

// Reads MFT record 'recNum's reparse point from the MFT: from the record itself or, via its $ATTRIBUTE_LIST, from the
// extension record holding it. Returns kAttr_Found, kAttr_NotFound (the file has no reparse point), or why it couldn't
// tell. Called with arc->mftLock held, and only while no other item stream of the handle is open.
static EFindAttr ReadReparseFromMft(ShimArchive *arc, UInt32 recNum, CByteBuffer &reparse, const char *&why)
{
  IInArchive *a = arc->link.GetArchive();
  why = "";
  CMyComPtr<IInStream> mft;
  if (!OpenMft(arc, mft, why))
    return kAttr_Bad;
  const UInt32 recordSize = arc->mftRecordSize;

  CByteBuffer rec(recordSize);
  if (!ReadMftRecord(mft, recordSize, recNum, rec))
  {
    why = "its MFT record can't be read";
    return kAttr_Bad;
  }
  EFindAttr res = FindResidentAttr(rec, recordSize, kAttrType_ReparsePoint, reparse);
  if (res != kAttr_NotFound)
  {
    if (res != kAttr_Found)
      why = res == kAttr_Bad ? "its MFT record's attributes can't be parsed" : "its reparse point isn't resident";
    return res;
  }

  CByteBuffer list;
  CNonResidentAttr listWhere;
  res = FindResidentAttr(rec, recordSize, kAttrType_AttributeList, list, &listWhere);
  if (res == kAttr_NonResident)
  {
    res = ReadNonResidentValue(arc, listWhere, list) ? kAttr_Found : kAttr_NonResident;
    // That read moved the input stream under the $MFT's item stream, which assumes the input is still where it left
    // it while it reads on from the same position. Start a fresh one.
    mft.Release();
    if (res == kAttr_Found && !OpenItemInStream(a, (UInt32)arc->mftItem, mft))
    {
      why = "the $MFT can't be reopened";
      return kAttr_Bad;
    }
    if (res != kAttr_Found)
      why = "its non-resident $ATTRIBUTE_LIST can't be read";
  }
  else if (res == kAttr_Bad)
    why = "its MFT record's attributes can't be parsed";
  if (res != kAttr_Found)
    return res;   // no attribute list, so no reparse point; or one we can't read
  // $ATTRIBUTE_LIST entries: +0 type, +4 entry length, +6 name length, +7 name offset, +8 lowest VCN, +16 the MFT
  // reference of the record holding the attribute, +24 attribute id
  for (size_t pos = 0; pos + 0x1A <= list.Size(); )
  {
    const Byte *e = (const Byte *)list + pos;
    const UInt32 entryLen = GetUi16(e + 4);
    if (entryLen < 0x1A || entryLen > list.Size() - pos)
    {
      why = "its $ATTRIBUTE_LIST can't be parsed";
      return kAttr_Bad;
    }
    if (GetUi32(e) == kAttrType_ReparsePoint)
    {
      const UInt64 extRec = GetUi64(e + 0x10) & kMftRefRecordMask;
      if (extRec == recNum)
        return kAttr_NotFound;   // listed in the base record, where it isn't
      CByteBuffer ext(recordSize);
      if (!ReadMftRecord(mft, recordSize, extRec, ext))
      {
        why = "the extension record holding its reparse point can't be read";
        return kAttr_Bad;
      }
      if ((GetUi64((const Byte *)ext + 0x20) & kMftRefRecordMask) != recNum)
      {
        why = "the record its $ATTRIBUTE_LIST names isn't one of its extension records";
        return kAttr_Bad;
      }
      res = FindResidentAttr(ext, recordSize, kAttrType_ReparsePoint, reparse);
      if (res != kAttr_Found)
        why = res == kAttr_NonResident ? "its reparse point isn't resident" : "its extension record's attributes can't be parsed";
      return res;
    }
    pos += entryLen;
  }
  return kAttr_NotFound;
}

// The last resort, for a file whose $ATTRIBUTE_LIST can't be read (seen in one image: the list's clusters, allocated in
// $Bitmap, read back as zeros): find its reparse point the way 7-Zip finds every file's extension records, by scanning the
// whole MFT for records whose base record is the file's. Runs at most once per handle, and records the WOF reparse
// point of every extension record that holds one. Called with arc->mftLock held, after ReadReparseFromMft has looked
// up the $MFT's item and record size.
static void ScanMftForWofReparse(ShimArchive *arc)
{
  if (arc->mftScanned)
    return;
  arc->mftScanned = true;
  const UInt32 recordSize = arc->mftRecordSize;
  IInArchive *a = arc->link.GetArchive();
  CMyComPtr<IInStream> mft;
  UInt64 mftSize = 0;
  if (arc->mftItem < 0 || recordSize == 0 || !OpenItemInStream(a, (UInt32)arc->mftItem, mft)
      || !GetItemUInt64(a, (UInt32)arc->mftItem, kpidSize, mftSize))
    return;
  const UInt32 recordsPerBlock = ((UInt32)1 << 20) / recordSize;
  CByteBuffer block((size_t)recordsPerBlock * recordSize);
  CByteBuffer reparse;
  if (InStream_SeekSet(mft, 0) != S_OK)
    return;
  for (UInt64 first = 0; first * recordSize < mftSize; first += recordsPerBlock)
  {
    UInt64 n = (mftSize - first * recordSize) / recordSize;
    if (n > recordsPerBlock)
      n = recordsPerBlock;
    if (n == 0 || ReadStream_FALSE(mft, block, (size_t)n * recordSize) != S_OK)
      return;
    for (UInt32 i = 0; i < (UInt32)n; i++)
    {
      Byte *rec = (Byte *)block + (size_t)i * recordSize;
      if (!ApplyMftFixups(rec, recordSize) || (GetUi16(rec + 0x16) & 1) == 0)   // flags: 1 = in use
        continue;
      const UInt64 base = GetUi64(rec + 0x20) & kMftRefRecordMask;
      if (base == 0 || base > 0xFFFFFFFF || FindResidentAttr(rec, recordSize, kAttrType_ReparsePoint, reparse) != kAttr_Found)
        continue;
      const CWofReparse r = ParseWofReparse(reparse, reparse.Size());
      if (r.State != SEVENZIP_WOF_NONE)
        arc->wofFromMft.emplace((UInt32)base, r);   // (a record read through its $ATTRIBUTE_LIST stays as it was)
    }
  }
}

static std::atomic<unsigned> g_numMftReparseFailures(0);

// The reparse point of a file 7-Zip reports none for, read from the MFT and cached by record number.
static CWofReparse GetWofReparseFromMft(ShimArchive *arc, UInt32 index)
{
  CWofReparse r = { SEVENZIP_WOF_UNSUPPORTED, 0 };
  IInArchive *a = arc->link.GetArchive();
  UInt64 recNum = 0;
  if (!GetItemUInt64(a, index, kpidINode, recNum) || recNum > 0xFFFFFFFF)
    return r;
  std::lock_guard<std::mutex> lock(arc->mftLock);
  const auto cached = arc->wofFromMft.find((UInt32)recNum);
  if (cached != arc->wofFromMft.end())
    return cached->second;
  CByteBuffer reparse;
  const char *why = "";
  const EFindAttr res = ReadReparseFromMft(arc, (UInt32)recNum, reparse, why);
  if (res == kAttr_Found)
    r = ParseWofReparse(reparse, reparse.Size());
  else if (res == kAttr_NotFound)
    r.State = SEVENZIP_WOF_NONE;   // a WofCompressedData stream on a file without a reparse point: not WOF-compressed
  else
  {
    ScanMftForWofReparse(arc);
    const auto found = arc->wofFromMft.find((UInt32)recNum);
    if (found != arc->wofFromMft.end())
      return found->second;
    if (g_numMftReparseFailures++ < 20)
      DIAG("item %u (MFT record %llu) has a WofCompressedData stream, but its reparse point couldn't be read from the MFT: %s",
           index, (unsigned long long)recNum, why);
  }
  arc->wofFromMft[(UInt32)recNum] = r;
  return r;
}

static void GetWofInfo(ShimArchive *arc, UInt32 index, bool isDir, bool isAltStream, CWofInfo &wof)
{
  wof.State = SEVENZIP_WOF_NONE;
  wof.Algorithm = 0;
  wof.BackingIndex = 0;
  // The reparse point belongs to the MFT record, so the file's other streams report it too; only the unnamed stream
  // is overlaid.
  if (isDir || isAltStream)
    return;
  IInArchive *a = arc->link.GetArchive();
  IArchiveGetRawProps *raw = arc->link.GetArchiveGetRawProps();
  if (!raw)
    return;
  const void *data = NULL;
  UInt32 size = 0, type = 0;
  int backing = -1;
  CWofReparse r;
  if (raw->GetRawProp(index, kpidNtReparse, &data, &size, &type) == S_OK && data && size != 0)
    r = ParseWofReparse((const Byte *)data, size);
  else
  {
    // No reparse point that 7-Zip knows of. A file with a WofCompressedData stream may still have one, in an MFT
    // extension record.
    backing = FindWofBackingStream(a, raw, index);
    if (backing < 0)
      return;
    r = GetWofReparseFromMft(arc, index);
  }
  wof.State = r.State;
  if (r.State != SEVENZIP_WOF_DECOMPRESSED)
    return;
  if (backing < 0)
    backing = FindWofBackingStream(a, raw, index);
  if (backing < 0)
  {
    wof.State = SEVENZIP_WOF_UNSUPPORTED;
    return;
  }
  wof.Algorithm = r.Algorithm;
  wof.BackingIndex = (UInt32)backing;
}

// ----------------------------------------------------------------------------
// Online-only files (cloud placeholders)
// ----------------------------------------------------------------------------
// A sync app built on Windows' Cloud Files API (OneDrive's Files On-Demand, and others) leaves a file it hasn't
// downloaded as a placeholder. The file keeps its size, but its unnamed $DATA stream is sparse with no clusters, so it
// reads as zeros; on a live system the cloud filter downloads the content when the file is read. NTFS marks such a file
// FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS ("not all of its data is on local storage"). Only a kernel-mode filter can set
// it, and it goes once the file is fully downloaded: a downloaded file keeps its cloud reparse point but not the
// attribute, and is served as usual.
//
// 7-Zip's kpidAttrib masks that attribute off (attrib & 0xFFFF), so the shim reads $STANDARD_INFORMATION from the
// file's MFT record itself. It does that only for a file that isn't empty or WOF-compressed and has a reparse point:
// every placeholder has one, and kpidAttrib keeps FILE_ATTRIBUTE_REPARSE_POINT. The reparse point itself isn't needed,
// which is as well: 7-Zip reports none when it's non-resident (1,156 of one image's 7,163 placeholders) or in an
// extension record.
static const UInt32 kFileAttrib_ReparsePoint = 0x400;             // FILE_ATTRIBUTE_REPARSE_POINT
static const UInt32 kFileAttrib_Offline = 0x1000;                 // FILE_ATTRIBUTE_OFFLINE
static const UInt32 kFileAttrib_RecallOnDataAccess = 0x400000;    // FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS
static const UInt32 kAttrType_StandardInformation = 0x10;

// Reads the file attributes in MFT record 'recNum's $STANDARD_INFORMATION (at +0x20), which is always in the base record.
// Called with arc->mftLock held, and only while no other item stream of the handle is open.
static bool ReadSiAttribFromMft(ShimArchive *arc, UInt32 recNum, UInt32 &attrib, const char *&why)
{
  CMyComPtr<IInStream> mft;
  if (!OpenMft(arc, mft, why))
    return false;
  const UInt32 recordSize = arc->mftRecordSize;
  CByteBuffer rec(recordSize);
  if (!ReadMftRecord(mft, recordSize, recNum, rec))
  {
    why = "its MFT record can't be read";
    return false;
  }
  CByteBuffer si;
  if (FindResidentAttr(rec, recordSize, kAttrType_StandardInformation, si) != kAttr_Found || si.Size() < 0x24)
  {
    why = "its MFT record has no readable $STANDARD_INFORMATION";
    return false;
  }
  attrib = GetUi32((const Byte *)si + 0x20);
  return true;
}

static std::atomic<unsigned> g_numSiReadFailures(0);

// Whether the opened file system - the innermost archive - is NTFS. Other handlers' kpidAttrib can carry other bits.
static bool IsNtfs(ShimArchive *arc)
{
  if (arc->isNtfs < 0)
  {
    const CArc *last = arc->link.GetArc();
    arc->isNtfs = last && last->FormatIndex >= 0
        && StringsAreEqualNoCase_Ascii(arc->codecs->Formats[(unsigned)last->FormatIndex].Name, "NTFS") ? 1 : 0;
  }
  return arc->isNtfs == 1;
}

// Whether the file's content isn't (all) on the volume, as an online-only cloud file's isn't (see above).
static bool IsContentNotLocal(ShimArchive *arc, UInt32 index, bool isDir, bool isAltStream, uint8_t wofState)
{
  if (isDir || isAltStream || wofState != SEVENZIP_WOF_NONE || !IsNtfs(arc))
    return false;
  IInArchive *a = arc->link.GetArchive();
  UInt64 size = 0;
  if (!GetItemUInt64(a, index, kpidSize, size) || size == 0)
    return false;   // an empty file has nothing to download
  UInt32 attrib = 0;
  {
    NCOM::CPropVariant prop;
    if (a->GetProperty(index, kpidAttrib, &prop) != S_OK || prop.vt != VT_UI4)
      return false;
    attrib = prop.ulVal;
  }
  UInt64 recNum = 0;
  if ((attrib & kFileAttrib_ReparsePoint) == 0 || !GetItemUInt64(a, index, kpidINode, recNum) || recNum > 0xFFFFFFFF)
    return false;

  std::lock_guard<std::mutex> lock(arc->mftLock);
  const auto cached = arc->notLocalFromMft.find((UInt32)recNum);
  if (cached != arc->notLocalFromMft.end())
    return cached->second;
  bool notLocal;
  UInt32 siAttrib = 0;
  const char *why = "";
  if (ReadSiAttribFromMft(arc, (UInt32)recNum, siAttrib, why))
    notLocal = (siAttrib & kFileAttrib_RecallOnDataAccess) != 0;
  else
  {
    // Fall back on what 7-Zip does report. A placeholder that has nothing downloaded is also offline, with no clusters.
    UInt64 packSize = 1;
    notLocal = (attrib & kFileAttrib_Offline) != 0 && GetItemUInt64(a, index, kpidPackSize, packSize) && packSize == 0;
    if (g_numSiReadFailures++ < 20)
      DIAG("item %u (MFT record %llu) has a reparse point, but its attributes couldn't be read from the MFT: %s. Taken as %s.",
           index, (unsigned long long)recNum, why, notLocal ? "online-only (offline, no clusters)" : "on the volume");
  }
  arc->notLocalFromMft[(UInt32)recNum] = notLocal;
  return notLocal;
}

// A WOF file whose compressed data isn't all in the image (its volume imaged before Windows had finished writing it) fails
// on every chunk a read touches there, and the host reads such a file again in small blocks to serve zeros for the chunks
// that fail. So only the first few failures are shown.
static const unsigned kMaxWofFailureDiags = 20;
static std::atomic<unsigned> g_numWofFailureDiags(0);

static bool ShowWofFailure()
{
  const unsigned n = g_numWofFailureDiags++;
  if (n == kMaxWofFailureDiags)
    DIAG("WOF: more chunks failed to decode or locate; those failures aren't shown");
  return n < kMaxWofFailureDiags;
}

// A seekable stream of a WOF file's decompressed content, decoding the chunks a read touches from WofCompressedData.
class CWofInStream Z7_final :
  public IInStream,
  public CMyUnknownImp
{
  Z7_IFACES_IMP_UNK_2(ISequentialInStream, IInStream)

  // A read decodes its chunks in runs: one read of a run's chunk-table entries, one of its compressed bytes. A run is
  // at most this many chunks and compressed bytes (a chunk is at most 32 KiB, so one chunk always fits).
  static const unsigned kMaxRunChunks = 64;
  static const UInt32 kMaxRunPackSize = (UInt32)1 << 18;
  // The decoders may read up to 32 bytes past a chunk's compressed bytes, and write past the end of its output.
  static const unsigned kInputPad = 32;
  static const unsigned kOutputPad = 64;

  CMyComPtr<IInStream> _packed;   // WofCompressedData
  UInt64 _packedDataSize;         // its size less the chunk table
  UInt64 _size;                   // the decompressed size (the file's size)
  UInt64 _pos;
  UInt32 _algorithm;
  unsigned _chunkBits;
  unsigned _entryBits;            // log2 of a chunk-table entry's size: 2, or 3 for a file of 4 GiB or more
  UInt64 _numChunks;
  UInt64 _tableSize;
  UInt32 _index;                  // the file's item, for diagnostics

  UInt64 _cachedChunk;            // the chunk whose content is in _chunkBuf, or (UInt64)-1
  UInt32 _cachedLen;
  CByteBuffer _chunkBuf;
  CByteBuffer _tableBuf;
  CByteBuffer _packBuf;           // the run's compressed bytes
  UInt64 _runFirst;               // the run's first chunk
  unsigned _runLen;               // and its number of chunks
  UInt64 _runBounds[kMaxRunChunks + 1];   // the offsets (after the table) where the run's chunks start, then where its last ends
  CMyUniquePtr<NCompress::NLzx::CDecoder> _lzx;

  UInt32 ChunkLen(UInt64 chunk) const
  {
    const UInt64 rem = _size - (chunk << _chunkBits);
    const UInt32 chunkSize = (UInt32)1 << _chunkBits;
    return rem < chunkSize ? (UInt32)rem : chunkSize;
  }

  HRESULT ReadRun(UInt64 first, UInt64 last);
  HRESULT DecodeChunk(UInt64 chunk);

public:
  CWofInStream(): _packedDataSize(0), _size(0), _pos(0), _algorithm(0), _chunkBits(0), _entryBits(2),
      _numChunks(0), _tableSize(0), _index(0), _cachedChunk((UInt64)(Int64)-1), _cachedLen(0),
      _runFirst(0), _runLen(0) {}

  HRESULT Init(IInStream *packed, UInt64 packedSize, UInt64 size, UInt32 algorithm, UInt32 index)
  {
    _packed = packed;
    _size = size;
    _algorithm = algorithm;
    _index = index;
    _chunkBits = WofChunkSizeBits(algorithm);
    if (_chunkBits == 0)
      return E_NOTIMPL;
    _entryBits = size < ((UInt64)1 << 32) ? 2 : 3;
    _numChunks = (size + ((UInt64)1 << _chunkBits) - 1) >> _chunkBits;
    _tableSize = _numChunks == 0 ? 0 : (_numChunks - 1) << _entryBits;
    if (_tableSize > packedSize)
    {
      DIAG("WOF item %u: WofCompressedData (%llu bytes) is smaller than its chunk table (%llu bytes)",
           index, (unsigned long long)packedSize, (unsigned long long)_tableSize);
      return S_FALSE;
    }
    _packedDataSize = packedSize - _tableSize;
    _chunkBuf.Alloc(((size_t)1 << _chunkBits) + kOutputPad);
    return S_OK;
  }
};

// Reads the chunk-table entries and compressed bytes of chunks first..last, or of as many of them as fit in a run.
HRESULT CWofInStream::ReadRun(UInt64 first, UInt64 last)
{
  _runLen = 0;
  if (last - first + 1 > kMaxRunChunks)
    last = first + kMaxRunChunks - 1;
  const unsigned n = (unsigned)(last - first + 1);

  // Entry k holds chunk k + 1's start. Chunk 0 starts at 0, and the end of the last chunk is the end of the data.
  UInt64 firstEntry = 0;
  if (_numChunks > 1)
  {
    firstEntry = first == 0 ? 0 : first - 1;
    const UInt64 lastEntry = last + 1 < _numChunks ? last : last - 1;
    const size_t tableBytes = (size_t)(lastEntry - firstEntry + 1) << _entryBits;
    _tableBuf.AllocAtLeast(tableBytes);
    RINOK(InStream_SeekSet(_packed, firstEntry << _entryBits))
    RINOK(ReadStream_FALSE(_packed, _tableBuf, tableBytes))
  }
  for (unsigned i = 0; i <= n; i++)
  {
    const UInt64 chunk = first + i;
    UInt64 bound;
    if (chunk == 0)
      bound = 0;
    else if (chunk == _numChunks)
      bound = _packedDataSize;
    else
    {
      const Byte *p = (const Byte *)_tableBuf + ((size_t)(chunk - 1 - firstEntry) << _entryBits);
      bound = _entryBits == 2 ? GetUi32(p) : GetUi64(p);
    }
    _runBounds[i] = bound;
    if (bound > _packedDataSize || (i != 0 && (bound < _runBounds[i - 1] || bound - _runBounds[i - 1] > ((UInt32)1 << _chunkBits))))
    {
      if (ShowWofFailure())
        DIAG("WOF item %u: chunk %llu has a bad chunk-table entry (%llu after %llu, of %llu bytes)", _index,
             (unsigned long long)(chunk - 1), (unsigned long long)bound,
             (unsigned long long)(i != 0 ? _runBounds[i - 1] : 0), (unsigned long long)_packedDataSize);
      return S_FALSE;
    }
  }

  unsigned len = 1;
  while (len < n && _runBounds[len + 1] - _runBounds[0] <= kMaxRunPackSize)
    len++;
  const size_t packBytes = (size_t)(_runBounds[len] - _runBounds[0]);
  _packBuf.AllocAtLeast(packBytes + kInputPad);
  RINOK(InStream_SeekSet(_packed, _tableSize + _runBounds[0]))
  RINOK(ReadStream_FALSE(_packed, _packBuf, packBytes))
  memset((Byte *)_packBuf + packBytes, 0xff, kInputPad);
  _runFirst = first;
  _runLen = len;
  return S_OK;
}

// Decodes a chunk of the current run into _chunkBuf.
HRESULT CWofInStream::DecodeChunk(UInt64 chunk)
{
  _cachedChunk = (UInt64)(Int64)-1;
  const unsigned i = (unsigned)(chunk - _runFirst);
  Byte *in = (Byte *)_packBuf + (size_t)(_runBounds[i] - _runBounds[0]);
  const UInt32 inSize = (UInt32)(_runBounds[i + 1] - _runBounds[i]);
  const UInt32 outLen = ChunkLen(chunk);
  HRESULT res = S_FALSE;
  if (inSize == outLen)
  {
    memcpy(_chunkBuf, in, outLen);    // stored raw: compressing it didn't make it smaller
    res = S_OK;
  }
  else if (inSize < ((UInt32)1 << _chunkBits))
  {
    // Like 7-Zip's WIM handler, give the decoder 0xFF past the chunk's input rather than the next chunk's bytes.
    Byte saved[kInputPad];
    memcpy(saved, in + inSize, kInputPad);
    memset(in + inSize, 0xff, kInputPad);
    if (_algorithm == SEVENZIP_WOF_LZX)
    {
      _lzx.Create_if_Empty();
      _lzx->Set_WimMode(true);
      res = _lzx->Set_ExternalWindow_DictBits(_chunkBuf, _chunkBits);
      if (res == S_OK)
      {
        _lzx->Set_KeepHistoryForNext(false);
        _lzx->Set_KeepHistory(false);
        res = _lzx->Code_WithExceedReadWrite(in, inSize, outLen);
        if (res == S_OK && (!_lzx->WasBlockFinished() || _lzx->GetUnpackSize() != outLen))
          res = S_FALSE;
      }
    }
    else
      res = NCompress::NXpress::Decode_WithExceedWrite(in, inSize, _chunkBuf, outLen);
    memcpy(in + inSize, saved, kInputPad);
  }
  if (res != S_OK)
  {
    if (ShowWofFailure())
      DIAG("WOF item %u: chunk %llu (%u bytes -> %u, algorithm %u) failed to decode, hr=0x%08X",
           _index, (unsigned long long)chunk, inSize, outLen, _algorithm, (unsigned)res);
    return res == S_OK ? S_FALSE : res;
  }
  _cachedChunk = chunk;
  _cachedLen = outLen;
  return S_OK;
}

Z7_COM7F_IMF(CWofInStream::Read(void *data, UInt32 size, UInt32 *processedSize))
{
  if (processedSize)
    *processedSize = 0;
  if (_pos >= _size || size == 0)
    return S_OK;
  if (size > _size - _pos)
    size = (UInt32)(_size - _pos);
  Byte *dest = (Byte *)data;
  UInt32 done = 0;
  HRESULT res = S_OK;
  while (done < size)
  {
    const UInt64 chunk = _pos >> _chunkBits;
    if (chunk != _cachedChunk)
    {
      if (_runLen == 0 || chunk < _runFirst || chunk >= _runFirst + _runLen)
      {
        res = ReadRun(chunk, (_pos + (size - done) - 1) >> _chunkBits);
        if (res != S_OK)
          break;
      }
      res = DecodeChunk(chunk);
      if (res != S_OK)
        break;
    }
    const UInt32 offset = (UInt32)(_pos & (((UInt64)1 << _chunkBits) - 1));
    UInt32 n = _cachedLen - offset;
    if (n > size - done)
      n = size - done;
    memcpy(dest + done, (const Byte *)_chunkBuf + offset, n);
    done += n;
    _pos += n;
  }
  if (processedSize)
    *processedSize = done;
  return res;
}

Z7_COM7F_IMF(CWofInStream::Seek(Int64 offset, UInt32 seekOrigin, UInt64 *newPosition))
{
  switch (seekOrigin)
  {
    case STREAM_SEEK_SET: break;
    case STREAM_SEEK_CUR: offset += (Int64)_pos; break;
    case STREAM_SEEK_END: offset += (Int64)_size; break;
    default: return STG_E_INVALIDFUNCTION;
  }
  if (offset < 0)
    return HRESULT_WIN32_ERROR_NEGATIVE_SEEK;
  _pos = (UInt64)offset;
  if (newPosition)
    *newPosition = _pos;
  return S_OK;
}

// ----------------------------------------------------------------------------
// Streams 7-Zip refuses: extension records a file's base record doesn't list
// ----------------------------------------------------------------------------
// NTFS finds a file's attributes in its base record and, if that holds an $ATTRIBUTE_LIST, in the extension records the
// list names. 7-Zip's NTFS handler instead merges in every in-use record that names the file as its base (with the
// file's sequence number). The two agree on a volume Windows dismounted cleanly, but not always on one imaged while
// Windows still had it mounted (Fast Startup, a crash): with its journal not replayed, a record can be in use and name a
// file as its base though the base record doesn't list it. In one such image, records held copies of a file's
// attributes, and a new $EA, while the file's base record still had no $ATTRIBUTE_LIST: NTFS had begun moving the
// attributes out, and the base record's new version never reached the disk. 7-Zip then finds the file's data stream
// twice and refuses it (DataParseExtents: its pieces overlap), so the file can't be read.
//
// When 7-Zip refuses a stream of a file (not one of the volume's own), the shim assembles it the way NTFS does and reads
// its clusters itself. It serves a resident stream, and a non-resident one that isn't compressed or encrypted: sparse
// runs read as zeros, as does anything past the initialized size. Anything else still fails.

static const UInt32 kAttrType_Data = 0x80;
static const UInt64 kNumNtfsSystemRecords = 16;   // 7-Zip's kNumSysRecs: the volume's own files, under [SYSTEM]
static const UInt32 kAttrFlag_Compressed = 0x0001;
static const UInt32 kAttrFlag_Encrypted = 0x4000;

// One $DATA attribute of a stream, from one MFT record
struct CStreamPiece
{
  bool NonResident;
  UInt32 Flags;
  UInt64 LowVcn, HighVcn;
  UInt64 AllocatedSize, Size, InitializedSize;   // valid in the piece at VCN 0
  CByteBuffer Data;                              // a resident piece's value, or a non-resident one's mapping pairs
  CStreamPiece(): NonResident(false), Flags(0), LowVcn(0), HighVcn(0), AllocatedSize(0), Size(0), InitializedSize(0) {}
};

static bool NtfsNameIs(const Byte *p, unsigned len, const UString &name)
{
  if (len != name.Len())
    return false;
  for (unsigned i = 0; i < len; i++)
    if (GetUi16(p + i * 2) != (UInt16)name[i])
      return false;
  return true;
}

// Adds the record's $DATA attributes named 'name' ("" for the unnamed stream) to 'pieces': all of them, or only the one
// whose attribute id is 'id' if that isn't -1. False if the record's attributes can't be parsed.
static bool FindDataPieces(const Byte *rec, UInt32 recordSize, const UString &name, int id, CObjectVector<CStreamPiece> &pieces)
{
  UInt32 used = GetUi32(rec + 0x18);
  if (used > recordSize)
    used = recordSize;
  for (UInt32 pos = GetUi16(rec + 0x14); pos + 8 <= used; )
  {
    const Byte *attr = rec + pos;
    if (GetUi32(attr) == kAttrType_End)
      return true;
    const UInt32 len = GetUi32(attr + 4);
    if (len < 0x18 || (len & 7) != 0 || len > used - pos)
      return false;
    const unsigned nameLen = attr[9];
    const UInt32 nameOffset = GetUi16(attr + 0x0A);
    if (GetUi32(attr) == kAttrType_Data && (id < 0 || GetUi16(attr + 0x0E) == (UInt32)id)
        && nameOffset + nameLen * 2 <= len && NtfsNameIs(attr + nameOffset, nameLen, name))
    {
      CStreamPiece &p = pieces.AddNew();
      p.NonResident = attr[8] != 0;
      p.Flags = GetUi16(attr + 0x0C);
      if (p.NonResident)
      {
        // +0x10 lowest VCN, +0x18 highest VCN, +0x20 mapping-pairs offset, +0x28 allocated size, +0x30 data size,
        // +0x38 initialized size
        if (len < 0x40)
          return false;
        const UInt32 pairsOffset = GetUi16(attr + 0x20);
        if (pairsOffset < 0x40 || pairsOffset > len)
          return false;
        p.LowVcn = GetUi64(attr + 0x10);
        p.HighVcn = GetUi64(attr + 0x18);
        p.AllocatedSize = GetUi64(attr + 0x28);
        p.Size = GetUi64(attr + 0x30);
        p.InitializedSize = GetUi64(attr + 0x38);
        p.Data.CopyFrom(attr + pairsOffset, len - pairsOffset);
      }
      else
      {
        const UInt32 valueLen = GetUi32(attr + 0x10);
        const UInt32 valueOffset = GetUi16(attr + 0x14);
        if (valueOffset > len || valueLen > len - valueOffset)
          return false;
        p.Size = p.InitializedSize = p.AllocatedSize = valueLen;
        p.Data.CopyFrom(attr + valueOffset, valueLen);
      }
    }
    pos += len;
  }
  return true;
}

static int ComparePiecesByVcn(void *const *p1, void *const *p2, void *)
{
  const CStreamPiece &a = *(*((const CStreamPiece *const *)p1));
  const CStreamPiece &b = *(*((const CStreamPiece *const *)p2));
  return a.LowVcn < b.LowVcn ? -1 : a.LowVcn > b.LowVcn ? 1 : 0;
}

// Assembles MFT record 'recNum's stream 'name' as NTFS does: from the base record and the extension records its
// $ATTRIBUTE_LIST names, never from a record that only names the file as its base. Called with arc->mftLock held, and
// only while no other item stream of the handle is open.
static bool AssembleStreamFromMft(ShimArchive *arc, UInt64 recNum, const UString &name, UInt32 clusterSize,
    CMftStreamLayout &layout, const char *&why)
{
  IInArchive *a = arc->link.GetArchive();
  CObjectVector<CStreamPiece> pieces;
  {
    CMyComPtr<IInStream> mft;
    if (!OpenMft(arc, mft, why))
      return false;
    const UInt32 recordSize = arc->mftRecordSize;
    CByteBuffer rec(recordSize);
    if (!ReadMftRecord(mft, recordSize, recNum, rec))
    {
      why = "its MFT record can't be read";
      return false;
    }
    if ((GetUi16((const Byte *)rec + 0x16) & 1) == 0 || (GetUi64((const Byte *)rec + 0x20) & kMftRefRecordMask) != 0)
    {
      why = "its MFT record isn't an in-use base record";
      return false;
    }
    if (!FindDataPieces(rec, recordSize, name, -1, pieces))
    {
      why = "its MFT record's attributes can't be parsed";
      return false;
    }
    CByteBuffer list;
    CNonResidentAttr listWhere;
    EFindAttr res = FindResidentAttr(rec, recordSize, kAttrType_AttributeList, list, &listWhere);
    if (res == kAttr_NonResident)
    {
      if (!ReadNonResidentValue(arc, listWhere, list))
      {
        why = "its non-resident $ATTRIBUTE_LIST can't be read";
        return false;
      }
      // That read moved the input stream under the $MFT's item stream (see ReadReparseFromMft): start a fresh one.
      mft.Release();
      if (!OpenItemInStream(a, (UInt32)arc->mftItem, mft))
      {
        why = "the $MFT can't be reopened";
        return false;
      }
      res = kAttr_Found;
    }
    if (res == kAttr_Bad)
    {
      why = "its MFT record's attributes can't be parsed";
      return false;
    }
    // The pieces in other records: the list's $DATA entries for this stream. Entries: +0 type, +4 entry length, +6 name
    // length, +7 name offset, +8 lowest VCN, +16 the MFT reference of the record holding the attribute, +24 attribute id.
    if (res == kAttr_Found)
      for (size_t pos = 0; pos < list.Size(); )
      {
        const Byte *e = (const Byte *)list + pos;
        const UInt32 entryLen = list.Size() - pos >= 0x1A ? GetUi16(e + 4) : 0;
        if (entryLen < 0x1A || entryLen > list.Size() - pos)
        {
          why = "its $ATTRIBUTE_LIST can't be parsed";
          return false;
        }
        const unsigned nameLen = e[6], nameOffset = e[7];
        const UInt64 extRec = GetUi64(e + 0x10) & kMftRefRecordMask;
        if (GetUi32(e) == kAttrType_Data && extRec != recNum && nameOffset + nameLen * 2 <= entryLen
            && NtfsNameIs(e + nameOffset, nameLen, name))
        {
          CByteBuffer ext(recordSize);
          if (!ReadMftRecord(mft, recordSize, extRec, ext) || (GetUi16((const Byte *)ext + 0x16) & 1) == 0
              || (GetUi64((const Byte *)ext + 0x20) & kMftRefRecordMask) != recNum)
          {
            why = "a record its $ATTRIBUTE_LIST names can't be read, or isn't one of its in-use extension records";
            return false;
          }
          if (!FindDataPieces(ext, recordSize, name, (int)GetUi16(e + 0x18), pieces))
          {
            why = "an extension record's attributes can't be parsed";
            return false;
          }
        }
        pos += entryLen;
      }
  }

  if (pieces.IsEmpty())
  {
    why = "it has no such stream";
    return false;
  }
  pieces.Sort(ComparePiecesByVcn, NULL);
  const CStreamPiece &p0 = pieces[0];
  if (!p0.NonResident)
  {
    if (pieces.Size() != 1)
    {
      why = "its stream is in pieces, one of them resident";
      return false;
    }
    layout.IsResident = true;
    layout.Resident.CopyFrom(p0.Data, p0.Data.Size());
    layout.Size = layout.InitializedSize = p0.Size;
    layout.Ok = true;
    return true;
  }
  if ((p0.Flags & (kAttrFlag_Compressed | kAttrFlag_Encrypted)) != 0)
  {
    why = "its stream is compressed or encrypted";
    return false;
  }
  if (p0.LowVcn != 0 || p0.AllocatedSize < p0.Size || p0.Size < p0.InitializedSize || (p0.AllocatedSize & (clusterSize - 1)) != 0)
  {
    why = "its stream's sizes don't add up";
    return false;
  }
  // Each piece's mapping pairs: runs of a header byte (low nibble: the length's size, high nibble: the LCN delta's size,
  // 0 for a sparse run), the run's length in clusters, then its first cluster as a signed delta from the previous run's
  // (from 0 in each piece).
  UInt64 vcn = 0;
  FOR_VECTOR (k, pieces)
  {
    const CStreamPiece &p = pieces[k];
    if (!p.NonResident || p.LowVcn != vcn)
    {
      why = "its stream's pieces don't line up";
      return false;
    }
    const Byte *m = p.Data;
    const size_t n = p.Data.Size();
    Int64 lcn = 0;
    for (size_t pos = 0; pos < n && m[pos] != 0; )
    {
      const unsigned lenBytes = m[pos] & 0xF, deltaBytes = m[pos] >> 4;
      pos++;
      if (lenBytes == 0 || lenBytes > 8 || deltaBytes > 8 || lenBytes + deltaBytes > n - pos)
      {
        why = "its runs can't be parsed";
        return false;
      }
      UInt64 runLen = 0;
      for (unsigned i = 0; i < lenBytes; i++)
        runLen |= (UInt64)m[pos + i] << (8 * i);
      pos += lenBytes;
      CClusterRun run;
      run.Vcn = vcn;
      run.Len = runLen;
      run.Lcn = -1;
      if (deltaBytes != 0)
      {
        UInt64 delta = 0;
        for (unsigned i = 0; i < deltaBytes; i++)
          delta |= (UInt64)m[pos + i] << (8 * i);
        if (deltaBytes < 8 && (m[pos + deltaBytes - 1] & 0x80) != 0)
          delta |= ~(UInt64)0 << (8 * deltaBytes);   // sign-extend
        pos += deltaBytes;
        lcn += (Int64)delta;
        if (lcn < 0)
        {
          why = "its runs can't be parsed";
          return false;
        }
        run.Lcn = lcn;
      }
      if (runLen == 0 || runLen > p.HighVcn + 1 - vcn)
      {
        why = "its runs don't fit its pieces";
        return false;
      }
      layout.Runs.Add(run);
      vcn += runLen;
    }
    if (vcn != p.HighVcn + 1)
    {
      why = "its runs don't fit its pieces";
      return false;
    }
  }
  if (vcn != p0.AllocatedSize / clusterSize)
  {
    why = "its runs don't cover its allocated size";
    return false;
  }
  layout.Size = p0.Size;
  layout.InitializedSize = p0.InitializedSize;
  layout.Ok = true;
  return true;
}

// A stream assembled by AssembleStreamFromMft: read from the volume's clusters, or from its value if it's resident.
class CMftDataInStream Z7_final :
  public IInStream,
  public CMyUnknownImp
{
  Z7_IFACES_IMP_UNK_2(ISequentialInStream, IInStream)
public:
  CMyComPtr<IInStream> Volume;   // the host's stream
  UInt64 VolumeOffset;           // where the volume starts in it
  UInt32 ClusterSize;
  CMftStreamLayout Layout;
  UInt64 Pos;
  CMftDataInStream(): VolumeOffset(0), ClusterSize(0), Pos(0) {}
};

Z7_COM7F_IMF(CMftDataInStream::Read(void *data, UInt32 size, UInt32 *processedSize))
{
  if (processedSize)
    *processedSize = 0;
  if (Pos >= Layout.Size || size == 0)
    return S_OK;
  if (size > Layout.Size - Pos)
    size = (UInt32)(Layout.Size - Pos);
  if (Layout.IsResident)
    memcpy(data, (const Byte *)Layout.Resident + (size_t)Pos, size);
  else if (Pos >= Layout.InitializedSize)
    memset(data, 0, size);          // NTFS reads zeros past the initialized size
  else
  {
    if (size > Layout.InitializedSize - Pos)
      size = (UInt32)(Layout.InitializedSize - Pos);
    // the run holding the position: the last one starting at or before its cluster
    const CRecordVector<CClusterRun> &runs = Layout.Runs;
    const UInt64 vcn = Pos / ClusterSize;
    unsigned left = 0, right = runs.Size();
    while (right - left > 1)
    {
      const unsigned mid = (left + right) / 2;
      if (runs[mid].Vcn <= vcn)
        left = mid;
      else
        right = mid;
    }
    if (runs.IsEmpty() || vcn < runs[left].Vcn || vcn - runs[left].Vcn >= runs[left].Len)
      return S_FALSE;               // (can't be: the runs cover the allocated size)
    const CClusterRun &run = runs[left];
    const UInt64 runEnd = (run.Vcn + run.Len) * ClusterSize;
    if (size > runEnd - Pos)
      size = (UInt32)(runEnd - Pos);
    if (run.Lcn < 0)
      memset(data, 0, size);        // a sparse run
    else
    {
      RINOK(InStream_SeekSet(Volume, VolumeOffset + (UInt64)run.Lcn * ClusterSize + (Pos - run.Vcn * ClusterSize)))
      RINOK(ReadStream_FALSE(Volume, data, size))
    }
  }
  Pos += size;
  if (processedSize)
    *processedSize = size;
  return S_OK;
}

Z7_COM7F_IMF(CMftDataInStream::Seek(Int64 offset, UInt32 seekOrigin, UInt64 *newPosition))
{
  switch (seekOrigin)
  {
    case STREAM_SEEK_SET: break;
    case STREAM_SEEK_CUR: offset += (Int64)Pos; break;
    case STREAM_SEEK_END: offset += (Int64)Layout.Size; break;
    default: return STG_E_INVALIDFUNCTION;
  }
  if (offset < 0)
    return HRESULT_WIN32_ERROR_NEGATIVE_SEEK;
  Pos = (UInt64)offset;
  if (newPosition)
    *newPosition = Pos;
  return S_OK;
}

static std::atomic<unsigned> g_numStreamsFromMft(0);

// After 7-Zip refused item 'index''s stream: the stream as NTFS assembles it, if it can be. Called only while no other
// item stream of the handle is open (the assembly reads the MFT, and the stream reads the volume, through the handle's
// input stream).
static bool OpenStreamFromMft(ShimArchive *arc, UInt32 index, CMyComPtr<IInStream> &stream)
{
  // The volume must be the host's stream itself, as it is for a partition image (see ReadNonResidentValue).
  if (!IsNtfs(arc) || arc->link.Arcs.Size() != 1)
    return false;
  IInArchive *a = arc->link.GetArchive();
  bool isDir = false;
  Archive_IsItem_Dir(a, index, isDir);
  UInt64 recNum = 0;
  if (isDir || !GetItemUInt64(a, index, kpidINode, recNum) || recNum < kNumNtfsSystemRecords || recNum > 0xFFFFFFFF)
    return false;
  const Int64 volumeOffset = arc->link.Arcs[0].GetGlobalOffset();
  UInt32 clusterSize = 0;
  {
    NCOM::CPropVariant prop;
    if (volumeOffset < 0 || a->GetArchiveProperty(kpidClusterSize, &prop) != S_OK || prop.vt != VT_UI4)
      return false;
    clusterSize = prop.ulVal;
  }
  if (clusterSize < 512 || (clusterSize & (clusterSize - 1)) != 0)
    return false;

  std::lock_guard<std::mutex> lock(arc->mftLock);
  auto found = arc->streamsFromMft.find(index);
  if (found == arc->streamsFromMft.end())
  {
    UString name;   // the stream's name: "" for the file's unnamed stream
    if (IsItemAltStream(a, index))
    {
      NCOM::CPropVariant prop;
      if (a->GetProperty(index, kpidName, &prop) != S_OK || prop.vt != VT_BSTR)
        return false;
      name = prop.bstrVal;
    }
    CMftStreamLayout layout;
    const char *why = "";
    const bool ok = AssembleStreamFromMft(arc, recNum, name, clusterSize, layout, why);
    if (g_numStreamsFromMft++ < 20)
    {
      if (ok)
        DIAG("item %u (MFT record %llu): 7-Zip refused its stream, so it's read the way NTFS reads it, from the file's "
             "base record and the extension records that lists", index, (unsigned long long)recNum);
      else
        DIAG("item %u (MFT record %llu): 7-Zip refused its stream, and it can't be read from the MFT either: %s",
             index, (unsigned long long)recNum, why);
    }
    found = arc->streamsFromMft.emplace(index, layout).first;
  }
  if (!found->second.Ok)
    return false;
  CMftDataInStream *spec = new CMftDataInStream;
  stream = spec;
  spec->Volume = arc->inStream;
  spec->VolumeOffset = (UInt64)volumeOffset;
  spec->ClusterSize = clusterSize;
  spec->Layout = found->second;
  return true;
}

extern "C" {

LIB7Z_API int32_t SevenZip_Open(
    const SevenZipInStreamCallbacks* in, void* inCtx,
    const wchar_t* sevenZipDllPath, uint8_t recursive,
    SevenZipArchiveHandle* outHandle)
{
  if (outHandle) *outHandle = NULL;
  if (!in || !in->read || !in->seek || !sevenZipDllPath || !outHandle)
    return E_INVALIDARG;

  // Not SHIM_TRY: a failure part-way through must also free the half-built archive.
  ShimArchive *arc = NULL;
  try
  {
  arc = new ShimArchive();

  arc->codecs = new CCodecs;
  { ICompressCodecsInfo *unk = arc->codecs; unk->AddRef(); }

  HRESULT hr = arc->codecs->LoadDll(WCharToFString(sevenZipDllPath), true);
  if (hr != S_OK) { DIAG("LoadDll failed hr=0x%08X", (unsigned)hr); delete arc; return hr; }
  if (arc->codecs->Formats.Size() == 0) { DIAG("no formats loaded from 7z.dll"); delete arc; return E_FAIL; }

  CCallbackInStream *inSpec = new CCallbackInStream;
  arc->inStream = inSpec;
  inSpec->ReadFn = in->read;
  inSpec->SeekFn = in->seek;
  inSpec->Ctx = inCtx;

  // COpenOptions leaves these as null/garbage; CArchiveLink::Open dereferences all three.
  // Empty containers == auto-detect, no excluded formats, no open properties.
  CObjectVector<COpenType> openTypes;
  CIntVector excludedFormats;
  CObjectVector<CProperty> openProps;

  COpenOptions options;
  options.codecs = arc->codecs;
  options.stream = arc->inStream;
  options.types = &openTypes;
  options.excludedFormats = &excludedFormats;
  options.props = &openProps;
  // recursive: open nested archives/filesystems "inside" (browse a partition's files). When false,
  // open only the outer container (e.g. enumerate a drive image's partition table).
  options.openType.Recursive = (recursive != 0);

  hr = arc->link.Open(options);
  // "opened" but no handler recognised the data == not an archive/filesystem (e.g. a raw bios_grub
  // partition). Normalise that to S_FALSE so the host can tell it apart from a genuine error.
  if (hr == S_OK && arc->link.Arcs.Size() == 0)
    hr = S_FALSE;
  if (hr != S_OK)
  {
    // S_FALSE ("not a recognised archive/filesystem", e.g. a raw bios_grub partition) is expected
    // and handled by the host - don't treat it as noise. Only diagnose genuine failures.
    if (hr != S_FALSE)
    {
      const CArcErrorInfo &e = arc->link.NonOpen_ErrorInfo;
      DIAG("link.Open hr=0x%08X arcs=%u nonOpenFmtIdx=%d errFlags=0x%08X warnFlags=0x%08X",
           (unsigned)hr, (unsigned)arc->link.Arcs.Size(), e.ErrorFormatIndex,
           (unsigned)e.GetErrorFlags(), (unsigned)e.GetWarningFlags());
    }
    delete arc;
    // Return the real HRESULT. S_FALSE (0x00000001) distinctly means "not a recognised
    // archive/filesystem"; genuine failures return their own error codes.
    return hr;
  }

  *outHandle = arc;
  return S_OK;
  }
  catch (const std::bad_alloc &) { DIAG("SevenZip_Open: out of memory"); DeleteQuietly(arc); return E_OUTOFMEMORY; }
  catch (...) { DIAG("SevenZip_Open: unexpected C++ exception"); DeleteQuietly(arc); return E_FAIL; }
}

LIB7Z_API int32_t SevenZip_GetItemCount(SevenZipArchiveHandle handle, uint32_t* outCount)
{
  if (!handle || !outCount) return E_INVALIDARG;
  SHIM_TRY
  ShimArchive *arc = (ShimArchive*)handle;
  UInt32 n = 0;
  const HRESULT hr = arc->link.GetArchive()->GetNumberOfItems(&n);
  *outCount = n;
  return hr;
  SHIM_CATCH("SevenZip_GetItemCount")
}

LIB7Z_API int32_t SevenZip_GetItem(
    SevenZipArchiveHandle handle, uint32_t index,
    SevenZipItemInfo* outInfo,
    wchar_t* pathBuf, uint32_t pathBufChars, uint32_t* outPathChars)
{
  if (!handle || !outInfo) return E_INVALIDARG;
  SHIM_TRY
  ShimArchive *arc = (ShimArchive*)handle;
  IInArchive *a = arc->link.GetArchive();

  UString path;
  HRESULT hr = arc->link.GetArc()->GetItem_Path(index, path);
  if (hr != S_OK) return hr;

  if (outPathChars) *outPathChars = (uint32_t)path.Len();
  if (pathBuf && pathBufChars > 0)
  {
    uint32_t n = (uint32_t)path.Len();
    if (n > pathBufChars - 1) n = pathBufChars - 1;
    if (n) memcpy(pathBuf, (const wchar_t*)path, (size_t)n * sizeof(wchar_t));
    pathBuf[n] = 0;
  }

  bool isDir = false;
  Archive_IsItem_Dir(a, index, isDir);
  outInfo->isDir = isDir ? 1 : 0;

  // An alternate data stream (NTFS "file:stream") is listed as its own item, its path the host's path + ':' + its
  // name. The host serves it as a stream of the file, not as a file of its own.
  const bool isAltStream = IsItemAltStream(a, index);
  outInfo->isAltStream = isAltStream ? 1 : 0;

  CWofInfo wof;
  GetWofInfo(arc, index, isDir, isAltStream, wof);
  outInfo->wof = wof.State;
  outInfo->wofAlgorithm = (uint8_t)wof.Algorithm;

  // An online-only cloud file: its content isn't in this file system, so its data stream would read as zeros
  outInfo->notLocal = IsContentNotLocal(arc, index, isDir, isAltStream, wof.State) ? 1 : 0;

  outInfo->size = 0;
  { NCOM::CPropVariant prop;
    if (a->GetProperty(index, kpidSize, &prop) == S_OK)
    { UInt64 v = 0; if (ConvertPropVariantToUInt64(prop, v)) outInfo->size = v; } }

  // kpidOffset: byte offset of the item within the stream (set for partitions in a drive image;
  // VT_EMPTY for ordinary files). Used to locate each partition's start in a raw/compressed drive image.
  outInfo->hasOffset = 0; outInfo->offset = 0;
  { NCOM::CPropVariant prop;
    if (a->GetProperty(index, kpidOffset, &prop) == S_OK)
    { UInt64 v = 0; if (ConvertPropVariantToUInt64(prop, v)) { outInfo->offset = (int64_t)v; outInfo->hasOffset = 1; } } }

  // kpidINode: for NTFS, the file's MFT record number (an alternate stream reports its file's)
  outInfo->hasINode = 0; outInfo->inode = 0;
  { UInt64 v = 0; if (GetItemUInt64(a, index, kpidINode, v)) { outInfo->inode = v; outInfo->hasINode = 1; } }

  outInfo->modifiedFileTime = outInfo->createdFileTime = outInfo->accessedFileTime = 0;
  { NCOM::CPropVariant prop; if (a->GetProperty(index, kpidMTime, &prop) == S_OK && prop.vt == VT_FILETIME) outInfo->modifiedFileTime = FileTimeToInt64(prop.filetime); }
  { NCOM::CPropVariant prop; if (a->GetProperty(index, kpidCTime, &prop) == S_OK && prop.vt == VT_FILETIME) outInfo->createdFileTime  = FileTimeToInt64(prop.filetime); }
  { NCOM::CPropVariant prop; if (a->GetProperty(index, kpidATime, &prop) == S_OK && prop.vt == VT_FILETIME) outInfo->accessedFileTime = FileTimeToInt64(prop.filetime); }

  return S_OK;
  SHIM_CATCH("SevenZip_GetItem")
}

// ----------------------------------------------------------------------------
// On-demand seekable per-item stream (IInArchiveGetStream)
// ----------------------------------------------------------------------------
struct ShimItemStream
{
  CMyComPtr<IInStream> stream;
};

LIB7Z_API int32_t SevenZip_OpenItemStream(
    SevenZipArchiveHandle handle, uint32_t index,
    SevenZipItemStreamHandle* outStream)
{
  if (outStream) *outStream = NULL;
  if (!handle || !outStream) return E_INVALIDARG;
  SHIM_TRY
  ShimArchive *arc = (ShimArchive*)handle;

  IInArchive *a = arc->link.GetArchive();
  CMyComPtr<IInArchiveGetStream> getStream;
  HRESULT hr = a->QueryInterface(IID_IInArchiveGetStream, (void**)&getStream);
  if (hr != S_OK || !getStream) { DIAG("handler has no IInArchiveGetStream hr=0x%08X", (unsigned)hr); return (hr == S_OK) ? E_NOINTERFACE : hr; }

  // A WOF-compressed file: serve its content, decompressed from its WofCompressedData stream, rather than the sparse
  // zeros of its unnamed stream. One whose content can't be served must fail rather than read as zeros.
  CWofInfo wof;
  {
    bool isDir = false;
    Archive_IsItem_Dir(a, index, isDir);
    GetWofInfo(arc, index, isDir, IsItemAltStream(a, index), wof);
  }
  if (wof.State == SEVENZIP_WOF_EXTERNAL || wof.State == SEVENZIP_WOF_UNSUPPORTED)
  {
    DIAG("item %u is WOF-compressed, but its content %s", index,
         wof.State == SEVENZIP_WOF_EXTERNAL ? "is in an external .wim file (WIMBoot)" : "can't be decoded");
    return HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED);
  }
  const UInt32 streamIndex = wof.State == SEVENZIP_WOF_DECOMPRESSED ? wof.BackingIndex : index;

  CMyComPtr<ISequentialInStream> seqStream;
  hr = getStream->GetStream(streamIndex, &seqStream);
  CMyComPtr<IInStream> inStream;
  if (hr == S_FALSE && OpenStreamFromMft(arc, streamIndex, inStream))
  {
    // 7-Zip refused it, but it reads as NTFS assembles it (see OpenStreamFromMft)
  }
  else
  {
    if (hr != S_OK) { DIAG("GetStream(%u) hr=0x%08X", streamIndex, (unsigned)hr); return hr; }
    if (!seqStream) { DIAG("GetStream(%u) returned null (item has no seekable stream)", streamIndex); return E_FAIL; }
    hr = seqStream->QueryInterface(IID_IInStream, (void**)&inStream);
    if (hr != S_OK || !inStream) { DIAG("item stream is not seekable (no IInStream) hr=0x%08X", (unsigned)hr); return (hr == S_OK) ? E_NOINTERFACE : hr; }
  }

  if (wof.State == SEVENZIP_WOF_DECOMPRESSED)
  {
    UInt64 size = 0, packedSize = 0;
    if (!GetItemUInt64(a, index, kpidSize, size) || !GetItemUInt64(a, wof.BackingIndex, kpidSize, packedSize))
    { DIAG("WOF item %u: no size for it or its WofCompressedData", index); return E_FAIL; }
    CWofInStream *wofSpec = new CWofInStream;
    CMyComPtr<IInStream> wofStream = wofSpec;
    hr = wofSpec->Init(inStream, packedSize, size, wof.Algorithm, index);
    if (hr != S_OK) return hr;
    inStream = wofStream;
  }

  ShimItemStream *item = new ShimItemStream();
  item->stream = inStream;
  *outStream = item;
  return S_OK;
  SHIM_CATCH("SevenZip_OpenItemStream")
}

LIB7Z_API int32_t SevenZip_ItemRead(
    SevenZipItemStreamHandle stream, void* buf, uint32_t size, uint32_t* processed)
{
  if (processed) *processed = 0;
  if (!stream) return E_INVALIDARG;
  SHIM_TRY
  ShimItemStream *item = (ShimItemStream*)stream;
  UInt32 got = 0;
  const HRESULT hr = item->stream->Read(buf, size, &got);
  if (processed) *processed = got;
  return hr;
  SHIM_CATCH("SevenZip_ItemRead")
}

LIB7Z_API int32_t SevenZip_ItemSeek(
    SevenZipItemStreamHandle stream, int64_t offset, uint32_t origin, uint64_t* newPosition)
{
  if (!stream) return E_INVALIDARG;
  SHIM_TRY
  ShimItemStream *item = (ShimItemStream*)stream;
  UInt64 newPos = 0;
  const HRESULT hr = item->stream->Seek(offset, origin, &newPos);
  if (newPosition) *newPosition = newPos;
  return hr;
  SHIM_CATCH("SevenZip_ItemSeek")
}

LIB7Z_API void SevenZip_ItemClose(SevenZipItemStreamHandle stream)
{
  try { if (stream) delete (ShimItemStream*)stream; } catch (...) {}
}

LIB7Z_API int32_t SevenZip_OpenWofStream(
    const SevenZipInStreamCallbacks* in, void* inCtx,
    uint64_t packedSize, uint64_t size, uint32_t algorithm,
    SevenZipItemStreamHandle* outStream)
{
  if (outStream) *outStream = NULL;
  if (!in || !in->read || !in->seek || !outStream) return E_INVALIDARG;
  SHIM_TRY
  CCallbackInStream *packedSpec = new CCallbackInStream;
  CMyComPtr<IInStream> packed = packedSpec;
  packedSpec->ReadFn = in->read;
  packedSpec->SeekFn = in->seek;
  packedSpec->Ctx = inCtx;

  CWofInStream *wofSpec = new CWofInStream;
  CMyComPtr<IInStream> wofStream = wofSpec;
  const HRESULT hr = wofSpec->Init(packed, packedSize, size, algorithm, 0);
  if (hr != S_OK) return hr;

  ShimItemStream *item = new ShimItemStream();
  item->stream = wofStream;
  *outStream = item;
  return S_OK;
  SHIM_CATCH("SevenZip_OpenWofStream")
}

LIB7Z_API void SevenZip_Close(SevenZipArchiveHandle handle)
{
  if (handle) DeleteQuietly((ShimArchive*)handle);
}

} // extern "C"
