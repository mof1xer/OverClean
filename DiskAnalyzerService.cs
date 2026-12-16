using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using SysCenter.Models;

namespace SysCenter.Services;

public class DiskAnalyzerService
{
    public string LastScanMode { get; private set; } = "";

    private const uint GenericRead = 0x80000000;
    private const uint FileShareReadWrite = 0x00000001 | 0x00000002;
    private const uint FileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const int FileBegin = 0;

    private static readonly IntPtr InvalidHandle = new(-1);
    private static readonly ConcurrentDictionary<string, DriveCache> Caches = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(90);

    private sealed class MftDirNode
    {
        public ulong Id;
        public ulong ParentId;
        public string Name = "";
        public bool IsReparsePoint;
        public long CachedTotalSize = -1;
        public int CachedTotalFiles = -1;
    }

    private struct DirectStats
    {
        public long Size;
        public int Files;
    }

    private sealed class DriveCache
    {
        public DateTime CachedAt;
        public Dictionary<ulong, MftDirNode> Dirs;
        public Dictionary<ulong, List<ulong>> ChildDirs;
        public Dictionary<ulong, DirectStats> DirectFiles;
    }

    private struct Run
    {
        public long DiskOffset;
        public long Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME { public uint dwLowDateTime; public uint dwHighDateTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public FILETIME CreationTime;
        public FILETIME LastAccessTime;
        public FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(IntPtr hFile, long liDistanceToMove,
        IntPtr lpNewFilePointer, uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile,
        out BY_HANDLE_FILE_INFORMATION lpFileInformation);

    // ================= PUBLIC API =================

    public List<FolderSizeItem> Scan(string rootPath, CancellationToken ct,
        IProgress<string> progress = null, bool forceRescan = false)
    {
        string fullPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullPath))
            return new List<FolderSizeItem>();

        string driveRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2)
            return ScanFallback(fullPath, ct, progress);

        try
        {
            var di = new DriveInfo(driveRoot);
            if (!di.IsReady || !di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return ScanFallback(fullPath, ct, progress);
        }
        catch { return ScanFallback(fullPath, ct, progress); }

        string key = driveRoot.Substring(0, 2).ToUpperInvariant();

        if (forceRescan) Caches.TryRemove(key, out _);

        DriveCache cache = null;
        bool fromCache = false;

        if (!forceRescan && Caches.TryGetValue(key, out var existing) &&
            (DateTime.UtcNow - existing.CachedAt) < CacheTtl)
        {
            cache = existing;
            fromCache = true;
        }

        if (cache == null)
        {
            cache = BuildDriveCache(key, ct, progress);
            if (cache == null)
                return ScanFallback(fullPath, ct, progress);
            Caches[key] = cache;
        }

        ulong rootId;
        string normRoot = fullPath.TrimEnd('\\');
        string normDrive = driveRoot.TrimEnd('\\');

        if (string.Equals(normRoot, normDrive, StringComparison.OrdinalIgnoreCase))
            rootId = 5;
        else
            rootId = GetMftIdForPath(fullPath);

        if (rootId == 0 || !cache.Dirs.ContainsKey(rootId))
            return ScanFallback(fullPath, ct, progress);

        var result = AggregateFromCache(cache, rootId, fullPath, ct);
        LastScanMode = fromCache ? "MFT (кэш)" : "MFT (быстро)";
        return result;
    }

    public Task<List<MftFileEntry>> GetTopFilesAsync(string rootPath, int topN,
        CancellationToken ct, IProgress<string> progress = null)
    {
        return Task.Run(() => GetTopFiles(rootPath, topN, ct, progress), ct);
    }

    public Task<List<MftFileEntry>> SearchFilesAsync(string rootPath, string query, int maxResults,
        CancellationToken ct, IProgress<string> progress = null)
    {
        return Task.Run(() => SearchFiles(rootPath, query, maxResults, ct, progress), ct);
    }

    // ================= TOP FILES / SEARCH =================

    private List<MftFileEntry> GetTopFiles(string rootPath, int topN, CancellationToken ct,
        IProgress<string> progress)
    {
        if (topN <= 0) topN = 50;

        string fullPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullPath)) return new List<MftFileEntry>();

        string driveRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2)
            return GetTopFilesFallback(fullPath, topN, ct, progress);

        try
        {
            var di = new DriveInfo(driveRoot);
            if (!di.IsReady || !di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return GetTopFilesFallback(fullPath, topN, ct, progress);
        }
        catch { return GetTopFilesFallback(fullPath, topN, ct, progress); }

        string key = driveRoot.Substring(0, 2).ToUpperInvariant();

        DriveCache cache = null;
        if (Caches.TryGetValue(key, out var existing) &&
            (DateTime.UtcNow - existing.CachedAt) < CacheTtl)
            cache = existing;
        else
        {
            cache = BuildDriveCache(key, ct, progress);
            if (cache == null)
                return GetTopFilesFallback(fullPath, topN, ct, progress);
            Caches[key] = cache;
        }

        ulong rootId = string.Equals(fullPath.TrimEnd('\\'), driveRoot.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase)
            ? 5
            : GetMftIdForPath(fullPath);

        if (rootId == 0 || !cache.Dirs.ContainsKey(rootId))
            return GetTopFilesFallback(fullPath, topN, ct, progress);

        var inRoot = ComputeInRoot(cache.Dirs, rootId);

        var top = new List<(ulong parentId, string name, long size)>();
        long minSize = -1;

        ForEachMftFile(key, ct, progress, (parentId, name, size) =>
        {
            if (!inRoot.TryGetValue(parentId, out bool ok) || !ok) return;
            if (size <= 0) return;

            if (top.Count < topN)
            {
                top.Add((parentId, name, size));
                if (top.Count == topN)
                {
                    top.Sort((a, b) => a.size.CompareTo(b.size));
                    minSize = top[0].size;
                }
            }
            else if (size > minSize)
            {
                top[0] = (parentId, name, size);
                top.Sort((a, b) => a.size.CompareTo(b.size));
                minSize = top[0].size;
            }
        });

        var result = new List<MftFileEntry>(top.Count);
        foreach (var t in top)
        {
            string full = BuildFullPath(cache.Dirs, t.parentId, rootId, t.name, fullPath);
            if (string.IsNullOrEmpty(full)) continue;

            int idx = full.LastIndexOf('\\');
            result.Add(new MftFileEntry
            {
                Name = t.name,
                FullPath = full,
                ParentPath = idx > 0 ? full.Substring(0, idx) : "",
                SizeBytes = t.size
            });
        }

        return result.OrderByDescending(x => x.SizeBytes).ToList();
    }

    private List<MftFileEntry> SearchFiles(string rootPath, string query, int maxResults,
        CancellationToken ct, IProgress<string> progress)
    {
        if (maxResults <= 0) maxResults = 300;
        if (string.IsNullOrWhiteSpace(query)) return new List<MftFileEntry>();

        string q = query.Trim();
        string fullPath = Path.GetFullPath(rootPath);
        if (!Directory.Exists(fullPath)) return new List<MftFileEntry>();

        string driveRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(driveRoot) || driveRoot.Length < 2)
            return SearchFilesFallback(fullPath, q, maxResults, ct, progress);

        try
        {
            var di = new DriveInfo(driveRoot);
            if (!di.IsReady || !di.DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return SearchFilesFallback(fullPath, q, maxResults, ct, progress);
        }
        catch { return SearchFilesFallback(fullPath, q, maxResults, ct, progress); }

        string key = driveRoot.Substring(0, 2).ToUpperInvariant();

        DriveCache cache = null;
        if (Caches.TryGetValue(key, out var existing) &&
            (DateTime.UtcNow - existing.CachedAt) < CacheTtl)
            cache = existing;
        else
        {
            cache = BuildDriveCache(key, ct, progress);
            if (cache == null)
                return SearchFilesFallback(fullPath, q, maxResults, ct, progress);
            Caches[key] = cache;
        }

        ulong rootId = string.Equals(fullPath.TrimEnd('\\'), driveRoot.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase)
            ? 5
            : GetMftIdForPath(fullPath);

        if (rootId == 0 || !cache.Dirs.ContainsKey(rootId))
            return SearchFilesFallback(fullPath, q, maxResults, ct, progress);

        var inRoot = ComputeInRoot(cache.Dirs, rootId);
        var found = new List<(ulong parentId, string name, long size)>();

        ForEachMftFile(key, ct, progress, (parentId, name, size) =>
        {
            if (found.Count >= maxResults) return;
            if (!inRoot.TryGetValue(parentId, out bool ok) || !ok) return;

            if (name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                found.Add((parentId, name, size));
        });

        var result = new List<MftFileEntry>(found.Count);
        foreach (var t in found)
        {
            string full = BuildFullPath(cache.Dirs, t.parentId, rootId, t.name, fullPath);
            if (string.IsNullOrEmpty(full)) continue;

            int idx = full.LastIndexOf('\\');
            result.Add(new MftFileEntry
            {
                Name = t.name,
                FullPath = full,
                ParentPath = idx > 0 ? full.Substring(0, idx) : "",
                SizeBytes = t.size
            });
        }

        return result.OrderByDescending(x => x.SizeBytes).ToList();
    }

    private static Dictionary<ulong, bool> ComputeInRoot(
        Dictionary<ulong, MftDirNode> dirs, ulong rootId)
    {
        var map = new Dictionary<ulong, bool>(dirs.Count);
        foreach (var kv in dirs)
        {
            ulong id = kv.Key;
            bool ok = false;
            ulong cur = id;

            int guard = 0;
            while (cur != 0 && guard++ < 512)
            {
                if (cur == rootId) { ok = true; break; }
                if (!dirs.TryGetValue(cur, out var node)) break;
                cur = node.ParentId;
            }

            map[id] = ok;
        }
        return map;
    }

    private static string BuildFullPath(Dictionary<ulong, MftDirNode> dirs,
        ulong parentId, ulong rootId, string fileName, string rootFullPath)
    {
        var parts = new List<string>(8);
        parts.Add(fileName);

        ulong cur = parentId;
        int guard = 0;

        while (cur != rootId && cur != 0 && guard++ < 512)
        {
            if (!dirs.TryGetValue(cur, out var node)) break;
            parts.Add(node.Name);
            cur = node.ParentId;
        }

        if (cur != rootId && rootId != 5) return null;
        parts.Reverse();

        string rel = string.Join("\\", parts);
        return rootFullPath.TrimEnd('\\') + "\\" + rel;
    }

    // ================= MFT READING =================

    private void ForEachMftFile(string driveLetter, CancellationToken ct,
        IProgress<string> progress, Action<ulong, string, long> onFile)
    {
        IntPtr handle = CreateFileW(@"\\.\" + driveLetter, GenericRead, FileShareReadWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

        if (handle == InvalidHandle || handle == IntPtr.Zero) return;

        try
        {
            if (!TryOpenMft(handle, out int recordSize, out int bytesPerSector,
                    out int clusterSize, out var runs))
                return;

            progress?.Report("Чтение MFT...");
            var reader = new BufferedRunReader(handle, runs);
            byte[] recBuf = new byte[recordSize];
            ulong recId = 0;

            while (reader.ReadBytes(recBuf, 0, recordSize) == recordSize)
            {
                if ((recId & 0x3FFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (recId > 0)
                        progress?.Report($"Чтение MFT: {recId:N0}...");
                }

                if (ApplyFixup(recBuf, recordSize, bytesPerSector))
                {
                    ushort flags = BitConverter.ToUInt16(recBuf, 0x16);
                    if ((flags & 0x01) != 0 && (flags & 0x02) == 0)
                    {
                        ulong baseRef = BitConverter.ToUInt64(recBuf, 0x20) & 0x0000FFFFFFFFFFFFUL;
                        if (baseRef == 0)
                        {
                            if (TryParseFileRecord(recBuf, recordSize, out ulong parentId,
                                    out string name, out long size, out _))
                            {
                                onFile(parentId, name, size);
                            }
                        }
                    }
                }

                recId++;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        finally
        {
            CloseHandle(handle);
        }
    }

    private bool TryOpenMft(IntPtr handle, out int recordSize, out int bytesPerSector,
        out int clusterSize, out List<Run> runs)
    {
        recordSize = 1024;
        bytesPerSector = 512;
        clusterSize = 4096;
        runs = null;

        try
        {
            byte[] boot = new byte[512];
            SetFilePointerEx(handle, 0, IntPtr.Zero, FileBegin);
            if (!ReadFile(handle, boot, 512, out uint br, IntPtr.Zero) || br < 512)
                return false;

            ushort bps = BitConverter.ToUInt16(boot, 0x0B);
            if (bps == 0) bps = 512;
            bytesPerSector = bps;

            byte spc = boot[0x0D];
            if (spc == 0) spc = 8;
            clusterSize = bytesPerSector * spc;

            ulong mftLcn = BitConverter.ToUInt64(boot, 0x30);
            sbyte cpr = (sbyte)boot[0x40];
            recordSize = cpr < 0 ? (1 << -cpr) : cpr * clusterSize;
            if (recordSize < 512 || recordSize > 65536) return false;

            byte[] mftRec = new byte[recordSize];
            long mftOffset = (long)(mftLcn * (ulong)clusterSize);

            SetFilePointerEx(handle, mftOffset, IntPtr.Zero, FileBegin);
            if (!ReadFile(handle, mftRec, (uint)recordSize, out br, IntPtr.Zero) || br != recordSize)
                return false;

            if (!ApplyFixup(mftRec, recordSize, bytesPerSector)) return false;

            runs = ParseMftDataRuns(mftRec, recordSize, clusterSize);
            return runs != null && runs.Count > 0;
        }
        catch { return false; }
    }

    private static bool TryParseFileRecord(byte[] recBuf, int recordSize,
        out ulong parentId, out string name, out long size, out bool isReparse)
    {
        parentId = 0;
        name = null;
        size = 0;
        isReparse = false;

        try
        {
            int attrOff = BitConverter.ToUInt16(recBuf, 0x14);
            string bestName = null;
            int bestPri = -1;
            ulong pId = 0;
            long fnSize = 0;
            bool fnReparse = false;
            long dataSize = -1;

            while (attrOff + 4 <= recordSize)
            {
                uint type = BitConverter.ToUInt32(recBuf, attrOff);
                if (type == 0xFFFFFFFF) break;

                uint len = BitConverter.ToUInt32(recBuf, attrOff + 4);
                if (len < 16 || attrOff + len > recordSize) break;

                byte nonRes = recBuf[attrOff + 8];

                if (type == 0x30 && nonRes == 0)
                {
                    int valOff = attrOff + BitConverter.ToUInt16(recBuf, attrOff + 0x14);
                    if (valOff + 0x42 <= attrOff + len)
                    {
                        ulong pref = BitConverter.ToUInt64(recBuf, valOff);
                        ulong pid = pref & 0x0000FFFFFFFFFFFFUL;
                        long realSize = BitConverter.ToInt64(recBuf, valOff + 0x30);
                        uint fnFlags = BitConverter.ToUInt32(recBuf, valOff + 0x38);
                        byte nLen = recBuf[valOff + 0x40];
                        byte ns = recBuf[valOff + 0x41];

                        if (valOff + 0x42 + nLen * 2 <= attrOff + len)
                        {
                            int pri = ns == 1 ? 3 : (ns == 3 ? 2 : (ns == 0 ? 1 : 0));
                            if (pri > bestPri)
                            {
                                bestPri = pri;
                                bestName = Encoding.Unicode.GetString(recBuf, valOff + 0x42, nLen * 2);
                                pId = pid;
                                fnSize = realSize;
                                fnReparse = (fnFlags & 0x00000400) != 0;
                            }
                        }
                    }
                }
                else if (type == 0x80)
                {
                    byte attrNameLen = recBuf[attrOff + 9];
                    if (attrNameLen == 0)
                    {
                        if (nonRes == 0)
                        {
                            if (attrOff + 0x14 <= attrOff + len)
                                dataSize = BitConverter.ToUInt32(recBuf, attrOff + 0x10);
                        }
                        else if (attrOff + 0x38 <= attrOff + len)
                        {
                            dataSize = BitConverter.ToInt64(recBuf, attrOff + 0x30);
                        }
                    }
                }

                attrOff += (int)len;
            }

            if (string.IsNullOrEmpty(bestName) || pId == 0) return false;

            parentId = pId;
            name = bestName;
            isReparse = fnReparse;
            size = dataSize >= 0 ? dataSize : Math.Max(0, fnSize);
            return true;
        }
        catch { return false; }
    }

    // ================= КЭШ И СКАН (без изменений по сути) =================

    private DriveCache BuildDriveCache(string driveLetter, CancellationToken ct, IProgress<string> progress)
    {
        IntPtr handle = CreateFileW(@"\\.\" + driveLetter, GenericRead, FileShareReadWrite,
            IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

        if (handle == InvalidHandle || handle == IntPtr.Zero) return null;

        try
        {
            if (!TryOpenMft(handle, out int recordSize, out int bytesPerSector,
                    out int clusterSize, out var runs))
                return null;

            progress?.Report("Чтение MFT...");
            var reader = new BufferedRunReader(handle, runs);
            var dirs = new Dictionary<ulong, MftDirNode>(16384);
            var childDirs = new Dictionary<ulong, List<ulong>>(16384);
            var directFiles = new Dictionary<ulong, DirectStats>(16384);

            byte[] recBuf = new byte[recordSize];
            ulong recId = 0;

            while (reader.ReadBytes(recBuf, 0, recordSize) == recordSize)
            {
                if ((recId & 0x3FFF) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                    if (recId > 0)
                        progress?.Report($"Чтение MFT: {recId:N0} записей...");
                }

                if (ApplyFixup(recBuf, recordSize, bytesPerSector))
                {
                    ushort flags = BitConverter.ToUInt16(recBuf, 0x16);
                    if ((flags & 0x01) != 0)
                    {
                        ulong baseRef = BitConverter.ToUInt64(recBuf, 0x20) & 0x0000FFFFFFFFFFFFUL;
                        if (baseRef == 0)
                        {
                            bool isDir = (flags & 0x02) != 0;

                            if (isDir)
                            {
                                if (recId >= 16)
                                {
                                    if (TryParseDirRecord(recBuf, recordSize, out ulong parentId,
                                            out string name, out bool reparse))
                                    {
                                        dirs[recId] = new MftDirNode
                                        {
                                            Id = recId,
                                            ParentId = parentId,
                                            Name = name,
                                            IsReparsePoint = reparse
                                        };
                                        if (!childDirs.TryGetValue(parentId, out var list))
                                        {
                                            list = new List<ulong>(4);
                                            childDirs[parentId] = list;
                                        }
                                        list.Add(recId);
                                    }
                                }
                            }
                            else
                            {
                                if (TryParseFileRecord(recBuf, recordSize, out ulong parentId,
                                        out _, out long size, out _))
                                {
                                    if (directFiles.TryGetValue(parentId, out var st))
                                    {
                                        st.Size += size;
                                        st.Files++;
                                        directFiles[parentId] = st;
                                    }
                                    else
                                    {
                                        directFiles[parentId] = new DirectStats { Size = size, Files = 1 };
                                    }
                                }
                            }
                        }
                    }
                }

                recId++;
            }

            progress?.Report("Построение дерева MFT завершено");

            return new DriveCache
            {
                CachedAt = DateTime.UtcNow,
                Dirs = dirs,
                ChildDirs = childDirs,
                DirectFiles = directFiles
            };
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
        finally { CloseHandle(handle); }
    }

    private static bool TryParseDirRecord(byte[] recBuf, int recordSize,
        out ulong parentId, out string name, out bool isReparse)
    {
        parentId = 0;
        name = null;
        isReparse = false;

        try
        {
            int attrOff = BitConverter.ToUInt16(recBuf, 0x14);
            string bestName = null;
            int bestPri = -1;
            ulong pId = 0;
            bool fnReparse = false;

            while (attrOff + 4 <= recordSize)
            {
                uint type = BitConverter.ToUInt32(recBuf, attrOff);
                if (type == 0xFFFFFFFF) break;
                uint len = BitConverter.ToUInt32(recBuf, attrOff + 4);
                if (len < 16 || attrOff + len > recordSize) break;

                if (type == 0x30 && recBuf[attrOff + 8] == 0)
                {
                    int valOff = attrOff + BitConverter.ToUInt16(recBuf, attrOff + 0x14);
                    if (valOff + 0x42 <= attrOff + len)
                    {
                        ulong pref = BitConverter.ToUInt64(recBuf, valOff);
                        ulong pid = pref & 0x0000FFFFFFFFFFFFUL;
                        uint fnFlags = BitConverter.ToUInt32(recBuf, valOff + 0x38);
                        byte nLen = recBuf[valOff + 0x40];
                        byte ns = recBuf[valOff + 0x41];

                        if (valOff + 0x42 + nLen * 2 <= attrOff + len)
                        {
                            int pri = ns == 1 ? 3 : (ns == 3 ? 2 : (ns == 0 ? 1 : 0));
                            if (pri > bestPri)
                            {
                                bestPri = pri;
                                bestName = Encoding.Unicode.GetString(recBuf, valOff + 0x42, nLen * 2);
                                pId = pid;
                                fnReparse = (fnFlags & 0x00000400) != 0;
                            }
                        }
                    }
                }

                attrOff += (int)len;
            }

            if (string.IsNullOrEmpty(bestName) || pId == 0) return false;

            parentId = pId;
            name = bestName;
            isReparse = fnReparse;
            return true;
        }
        catch { return false; }
    }

    private static bool ApplyFixup(byte[] buf, int recSize, int bytesPerSector)
    {
        if (buf[0] != 'F' || buf[1] != 'I' || buf[2] != 'L' || buf[3] != 'E')
            return false;

        int usaOff = BitConverter.ToUInt16(buf, 4);
        int usaCnt = BitConverter.ToUInt16(buf, 6);

        if (usaOff <= 0 || usaCnt < 1) return false;

        int maxCnt = recSize / bytesPerSector + 1;
        if (usaCnt > maxCnt) usaCnt = maxCnt;

        for (int i = 1; i < usaCnt; i++)
        {
            int secEnd = i * bytesPerSector - 2;
            int usaPos = usaOff + i * 2;

            if (secEnd >= 0 && secEnd + 1 < recSize && usaPos + 1 < recSize)
            {
                buf[secEnd] = buf[usaPos];
                buf[secEnd + 1] = buf[usaPos + 1];
            }
        }

        return true;
    }

    private static List<Run> ParseMftDataRuns(byte[] rec, int recSize, int clusterSize)
    {
        var runs = new List<Run>();
        int attrOff = BitConverter.ToUInt16(rec, 0x14);

        while (attrOff + 4 <= recSize)
        {
            uint type = BitConverter.ToUInt32(rec, attrOff);
            if (type == 0xFFFFFFFF) break;
            uint len = BitConverter.ToUInt32(rec, attrOff + 4);
            if (len < 16 || attrOff + len > recSize) break;

            byte nonRes = rec[attrOff + 8];

            if (type == 0x80 && nonRes == 1)
            {
                int runListOff = attrOff + BitConverter.ToUInt16(rec, attrOff + 0x20);
                int end = attrOff + (int)len;
                int p = runListOff;
                long lcn = 0;

                while (p < end)
                {
                    byte h = rec[p++];
                    if (h == 0) break;

                    int lenSize = h & 0x0F;
                    int offSize = (h >> 4) & 0x0F;
                    if (lenSize == 0 || p + lenSize + offSize > end) break;

                    ulong runClusters = 0;
                    for (int i = 0; i < lenSize; i++)
                        runClusters |= (ulong)rec[p + i] << (8 * i);
                    p += lenSize;

                    bool isSparse = offSize == 0;
                    long runOffset = 0;

                    if (!isSparse)
                    {
                        long val = 0;
                        for (int i = 0; i < offSize; i++)
                            val |= (long)rec[p + i] << (8 * i);
                        if ((rec[p + offSize - 1] & 0x80) != 0)
                            val |= -1L << (offSize * 8);
                        p += offSize;
                        runOffset = val;
                    }

                    lcn += runOffset;

                    if (!isSparse && runClusters > 0 && lcn >= 0)
                    {
                        runs.Add(new Run
                        {
                            DiskOffset = lcn * clusterSize,
                            Length = (long)runClusters * clusterSize
                        });
                    }
                }

                break;
            }

            attrOff += (int)len;
        }

        return runs;
    }

    private static ulong GetMftIdForPath(string path)
    {
        IntPtr h = CreateFileW(path, 0, FileShareAll, IntPtr.Zero, OpenExisting,
            FileFlagBackupSemantics, IntPtr.Zero);
        if (h == InvalidHandle || h == IntPtr.Zero) return 0;

        try
        {
            if (!GetFileInformationByHandle(h, out var info)) return 0;
            ulong id = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return id & 0x0000FFFFFFFFFFFFUL;
        }
        finally { CloseHandle(h); }
    }

    private static List<FolderSizeItem> AggregateFromCache(DriveCache cache,
        ulong rootId, string rootFullPath, CancellationToken ct)
    {
        var result = new List<FolderSizeItem>();

        if (cache.ChildDirs.TryGetValue(rootId, out var directChildren))
        {
            foreach (var cid in directChildren)
            {
                if (!cache.Dirs.TryGetValue(cid, out var node)) continue;
                if (node.IsReparsePoint) continue;

                GetDirectoryTotal(cache, cid, ct, out long totalSize, out int totalFiles);

                result.Add(new FolderSizeItem
                {
                    Path = Path.Combine(rootFullPath, node.Name),
                    Name = node.Name,
                    SizeBytes = totalSize,
                    FileCount = totalFiles
                });
            }
        }

        if (cache.DirectFiles.TryGetValue(rootId, out var rootDirect) && rootDirect.Files > 0)
        {
            result.Add(new FolderSizeItem
            {
                Path = rootFullPath,
                Name = "(файлы в корне)",
                SizeBytes = rootDirect.Size,
                FileCount = rootDirect.Files
            });
        }

        long totalAll = 0;
        foreach (var item in result) totalAll += item.SizeBytes;

        foreach (var item in result)
        {
            item.PercentOfTotal = totalAll > 0 ? item.SizeBytes * 100.0 / totalAll : 0;
        }

        return result.OrderByDescending(x => x.SizeBytes).ToList();
    }

    private static void GetDirectoryTotal(DriveCache cache, ulong dirId,
        CancellationToken ct, out long totalSize, out int totalFiles)
    {
        if (!cache.Dirs.TryGetValue(dirId, out var rootNode))
        {
            totalSize = 0;
            totalFiles = 0;
            return;
        }

        if (rootNode.CachedTotalSize >= 0 && rootNode.CachedTotalFiles >= 0)
        {
            totalSize = rootNode.CachedTotalSize;
            totalFiles = rootNode.CachedTotalFiles;
            return;
        }

        long size = 0;
        int count = 0;
        var stack = new Stack<ulong>();
        stack.Push(dirId);
        int iter = 0;

        while (stack.Count > 0)
        {
            if ((++iter & 1023) == 0) ct.ThrowIfCancellationRequested();

            ulong curId = stack.Pop();
            if (!cache.Dirs.TryGetValue(curId, out var cur)) continue;
            if (cur.IsReparsePoint) continue;

            if (cache.DirectFiles.TryGetValue(curId, out var direct))
            {
                size += direct.Size;
                count += direct.Files;
            }

            if (cache.ChildDirs.TryGetValue(curId, out var ch))
            {
                for (int i = 0; i < ch.Count; i++)
                {
                    ulong cid = ch[i];
                    if (cache.Dirs.TryGetValue(cid, out var cnode) && !cnode.IsReparsePoint)
                        stack.Push(cid);
                }
            }
        }

        rootNode.CachedTotalSize = size;
        rootNode.CachedTotalFiles = count;
        totalSize = size;
        totalFiles = count;
    }

    private sealed class BufferedRunReader
    {
        private readonly IntPtr _handle;
        private readonly List<Run> _runs;
        private int _runIndex;
        private long _runOffset;
        private readonly byte[] _buffer = new byte[2 * 1024 * 1024];
        private int _bufPos;
        private int _bufLen;

        public BufferedRunReader(IntPtr handle, List<Run> runs)
        {
            _handle = handle;
            _runs = runs;
        }

        public int ReadBytes(byte[] dest, int destOffset, int count)
        {
            int total = 0;
            while (count > 0)
            {
                if (_bufPos >= _bufLen)
                {
                    if (!Refill()) break;
                }

                int take = Math.Min(count, _bufLen - _bufPos);
                Buffer.BlockCopy(_buffer, _bufPos, dest, destOffset, take);
                _bufPos += take;
                destOffset += take;
                count -= take;
                total += take;
            }
            return total;
        }

        private bool Refill()
        {
            while (_runIndex < _runs.Count)
            {
                var run = _runs[_runIndex];
                if (_runOffset >= run.Length)
                {
                    _runIndex++;
                    _runOffset = 0;
                    continue;
                }

                long remaining = run.Length - _runOffset;
                int toRead = (int)Math.Min(_buffer.Length, remaining);
                if (toRead <= 0) return false;

                SetFilePointerEx(_handle, run.DiskOffset + _runOffset, IntPtr.Zero, FileBegin);

                if (!ReadFile(_handle, _buffer, (uint)toRead, out uint br, IntPtr.Zero) || br == 0)
                    return false;

                _bufPos = 0;
                _bufLen = (int)br;
                _runOffset += br;
                return true;
            }
            return false;
        }
    }

    // ================= FALLBACK (DirectoryInfo) =================

    private static readonly EnumerationOptions FastEnumOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchType = MatchType.Simple,
        ReturnSpecialDirectories = false
    };

    private List<FolderSizeItem> ScanFallback(string rootPath, CancellationToken ct,
        IProgress<string> progress = null)
    {
        LastScanMode = "обычный режим";
        var items = new List<FolderSizeItem>();
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) return items;

        ct.ThrowIfCancellationRequested();

        long rootFilesSize = 0;
        int rootFilesCount = 0;
        var topDirs = new List<string>();

        try
        {
            var rootInfo = new DirectoryInfo(rootPath);
            foreach (var entry in rootInfo.EnumerateFileSystemInfos("*", FastEnumOptions))
            {
                ct.ThrowIfCancellationRequested();
                if (entry is FileInfo fi)
                {
                    rootFilesSize += fi.Length;
                    rootFilesCount++;
                }
                else if (entry is DirectoryInfo di) topDirs.Add(di.FullName);
            }
        }
        catch { }

        progress?.Report($"Сканирование: {rootPath} ({topDirs.Count} папок)");

        var bag = new ConcurrentBag<FolderSizeItem>();
        var parallelOptions = new ParallelOptions
        {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 2, 8)
        };

        Parallel.ForEach(topDirs, parallelOptions, dir =>
        {
            ct.ThrowIfCancellationRequested();
            long size = 0;
            int count = 0;
            ScanDirectoryFast(dir, ref size, ref count, ct);
            var trimmed = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            bag.Add(new FolderSizeItem
            {
                Path = dir, Name = Path.GetFileName(trimmed), SizeBytes = size, FileCount = count
            });
        });

        long totalSize = 0;
        foreach (var item in bag) { items.Add(item); totalSize += item.SizeBytes; }

        if (rootFilesCount > 0)
        {
            items.Add(new FolderSizeItem
            {
                Path = rootPath, Name = "(файлы в корне)",
                SizeBytes = rootFilesSize, FileCount = rootFilesCount
            });
            totalSize += rootFilesSize;
        }

        foreach (var item in items)
            item.PercentOfTotal = totalSize > 0 ? item.SizeBytes * 100.0 / totalSize : 0;

        return items.OrderByDescending(x => x.SizeBytes).ToList();
    }

    private static void ScanDirectoryFast(string startDir, ref long size, ref int count, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(startDir);
        int dirsProcessed = 0;

        while (stack.Count > 0)
        {
            if ((++dirsProcessed & 31) == 0) ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();

            try
            {
                var di = new DirectoryInfo(dir);
                foreach (var entry in di.EnumerateFileSystemInfos("*", FastEnumOptions))
                {
                    if (entry is FileInfo fi) { size += fi.Length; count++; }
                    else if (entry is DirectoryInfo sub) stack.Push(sub.FullName);
                }
            }
            catch { }
        }
    }

    private List<MftFileEntry> GetTopFilesFallback(string rootPath, int topN,
        CancellationToken ct, IProgress<string> progress)
    {
        var list = new List<MftFileEntry>();
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            var di = new DirectoryInfo(rootPath);
            foreach (var fi in di.EnumerateFiles("*", opts))
            {
                ct.ThrowIfCancellationRequested();
                list.Add(new MftFileEntry
                {
                    Name = fi.Name,
                    FullPath = fi.FullName,
                    ParentPath = fi.DirectoryName ?? "",
                    SizeBytes = fi.Length
                });
            }
        }
        catch { }

        return list.OrderByDescending(x => x.SizeBytes).Take(topN).ToList();
    }

    private List<MftFileEntry> SearchFilesFallback(string rootPath, string query, int maxResults,
        CancellationToken ct, IProgress<string> progress)
    {
        var list = new List<MftFileEntry>();
        try
        {
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            };

            var di = new DirectoryInfo(rootPath);
            foreach (var fi in di.EnumerateFiles("*", opts))
            {
                ct.ThrowIfCancellationRequested();
                if (fi.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;

                list.Add(new MftFileEntry
                {
                    Name = fi.Name,
                    FullPath = fi.FullName,
                    ParentPath = fi.DirectoryName ?? "",
                    SizeBytes = fi.Length
                });

                if (list.Count >= maxResults) break;
            }
        }
        catch { }

        return list.OrderByDescending(x => x.SizeBytes).ToList();
    }
}