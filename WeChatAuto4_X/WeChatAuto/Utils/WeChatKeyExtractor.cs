using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using WeAutoCommon.Configs;
using WeChatAuto.Models;

namespace WeChatAuto.Utils
{
    /// <summary>
    /// 微信 4.x 数据库密钥只读扫描器。
    /// <para>
    /// 三条互补路径（与 wechatauto-replica 一致）：
    /// 1. 内存中 raw key <c>x'&lt;64位enc_key + 32位salt&gt;'</c> + DB 页 1 salt 反查；
    /// 2. <c>com.Tencent.WCDB.Config.Cipher</c> 配置对象 XOR 解码，提取逐库 raw key；
    /// 3. <c>weixin.dll</c> 的 <c>global_config</c> 主密钥 + PBKDF2 派生逐库密钥。
    /// </para>
    /// <para>
    /// 所有候选都用 SQLCipher 4 页 1 HMAC-SHA512 校验。
    /// 只用 <c>OpenProcess(PROCESS_VM_READ)</c> + <c>ReadProcessMemory</c> 读取目标进程内存，
    /// 不注入、不 hook、不写目标进程、不修改微信文件。
    /// </para>
    /// </summary>
    public static class WeChatKeyExtractor
    {
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint MEM_COMMIT = 0x1000;
        private const uint PAGE_GUARD = 0x100;
        private const int ChunkSize = 1024 * 1024;
        private const int PatternBytes = 99; // x' + 96 hex + '
        private const ulong MaxRegionSize = 256UL * 1024 * 1024;

        private static readonly Regex KeyPattern = new Regex(@"x'([0-9a-fA-F]{96})'", RegexOptions.Compiled);
        private static readonly SemaphoreSlim ScanLock = new SemaphoreSlim(1, 1);

        private static DateTime _lastScanUtc = DateTime.MinValue;
        private static List<WeChatDatabaseInfo> _lastResult;
        private static readonly System.Collections.Concurrent.ConcurrentQueue<string> ScanLogs =
            new System.Collections.Concurrent.ConcurrentQueue<string>();

        /// <summary>最近一次扫描的诊断日志。</summary>
        public static string[] GetLastLog() => ScanLogs.ToArray();

        /// <summary>
        /// 依次用 raw key 反查、Config.Cipher 对象解码、weixin.dll 主密钥派生提取数据库密钥，
        /// 每个候选都经页 1 HMAC 校验后合并写入 <c>wechatkey.dat</c>。
        /// </summary>
        public static List<WeChatDatabaseInfo> ScanAndCache(WeChatConfig config, Action<string> log = null)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            ScanLock.Wait();
            try
            {
                while (ScanLogs.TryDequeue(out _)) { }
                var originalLog = log;
                Action<string> capture = message =>
                {
                    ScanLogs.Enqueue(message ?? string.Empty);
                    originalLog?.Invoke(message);
                };
                log = capture;

                if (_lastResult != null && DateTime.UtcNow - _lastScanUtc < TimeSpan.FromSeconds(30))
                    return _lastResult;

                var storageRoot = WeChatStorageRootResolver.Resolve(config, null, log);
                if (string.IsNullOrWhiteSpace(storageRoot))
                {
                    log?.Invoke("自动扫描密钥失败：没有找到微信存储位置。");
                    return NoResult(WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile, log));
                }

                log?.Invoke($"微信存储位置：{storageRoot}");
                var dbRoots = FindDbStorageRoots(storageRoot);
                log?.Invoke($"发现 db_storage：{dbRoots.Count} 个");
                if (dbRoots.Count == 0)
                {
                    log?.Invoke("自动扫描密钥失败：存储位置下没有 db_storage。");
                    return NoResult(WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile, log));
                }

                var dbFiles = BuildDbInventory(dbRoots, log);
                log?.Invoke($"读取 DB 页 1：{dbFiles.Count} 个");
                if (dbFiles.Count == 0)
                {
                    log?.Invoke("自动扫描密钥失败：没有从 db_storage 读到完整的 DB 页。");
                    return NoResult(WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile, log));
                }

                var saltMap = BuildSaltMap(dbFiles);
                var found = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                var pids = FindWeChatProcessIds();
                log?.Invoke("微信相关进程：" + string.Join(",", pids));
                foreach (var pid in pids)
                    ScanProcess(pid, saltMap, found, log);

                var weixinPids = WeChatKeyProbe.FindWeixinProcessIds();
                log?.Invoke("Weixin.exe 进程：" + string.Join(",", weixinPids) + "（Config.Cipher / 主密钥提取）");
                string masterWxid = null;
                foreach (var pid in weixinPids)
                {
                    using (var probe = WeChatKeyProbe.Open(pid, log))
                    {
                        if (probe == null)
                            continue;

                        MergeKeys(found, probe.ScanConfigCipher(dbFiles), dbFiles);

                        var master = probe.ExtractMasterKey();
                        if (master != null)
                        {
                            masterWxid = string.IsNullOrEmpty(masterWxid) ? master.WxId : masterWxid;
                            var derived = WeChatKeyProbe.DeriveKeys(master, dbFiles, config.SqlCipherKdfIter);
                            log?.Invoke($"PID {pid}：主密钥派生校验通过 {derived.Count} 个 DB 密钥");
                            MergeKeys(found, derived, dbFiles);
                        }
                    }

                    if (CountCoveredDbs(found, dbFiles) == dbFiles.Count)
                        break;
                }

                if (found.Count == 0)
                {
                    log?.Invoke("自动扫描密钥失败：raw key / Config.Cipher / 主密钥均未找到可用密钥。" +
                                "请确认微信已登录并打开过聊天窗口，且 SDK 与微信进程权限一致。");
                    return NoResult(WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile, log));
                }

                var covered = CountCoveredDbs(found, dbFiles);
                if (covered < dbFiles.Count)
                    log?.Invoke($"警告：只有 {covered}/{dbFiles.Count} 个 DB 找到可用密钥，其余库读取时会失败。");

                var scanned = new List<WeChatDatabaseInfo>();
                foreach (var pair in found)
                {
                    var wxid = InferWxId(pair.Key);
                    if (found.Count == 1 && !string.IsNullOrWhiteSpace(masterWxid))
                        wxid = masterWxid;
                    scanned.Add(new WeChatDatabaseInfo
                    {
                        NickName = wxid,
                        OwnerWxId = wxid,
                        DbStorage = pair.Key,
                        WeChatStorageRoot = storageRoot,
                        Key = pair.Value.Values.FirstOrDefault(),
                        DbKeys = pair.Value
                    });
                }

                var merged = WeChatKeyFileStore.Load(WeChatLocalPaths.WeChatKeyFile, log);
                var scannedWxids = scanned.Select(s => s.OwnerWxId).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var scannedDbStorages = scanned.Select(s => s.DbStorage).ToHashSet(StringComparer.OrdinalIgnoreCase);
                merged.RemoveAll(e => e != null &&
                    (scannedWxids.Contains(e.OwnerWxId ?? string.Empty) ||
                     scannedDbStorages.Contains(e.DbStorage ?? string.Empty)));
                merged.AddRange(scanned);
                WeChatKeyFileStore.Save(WeChatLocalPaths.WeChatKeyFile, merged, log);

                log?.Invoke($"自动扫描密钥完成：识别 {scanned.Count} 个账号，缓存 {scanned.Sum(s => s.DbKeys.Count)} 个 DB 密钥" +
                            $"（覆盖 {covered}/{dbFiles.Count} 个 DB）。");
                return Cache(merged);
            }
            finally
            {
                ScanLock.Release();
            }
        }

        /// <summary>清空最近一次扫描缓存，强制下一轮重新扫描。</summary>
        public static void ResetCache()
        {
            ScanLock.Wait();
            try
            {
                _lastScanUtc = DateTime.MinValue;
                _lastResult = null;
            }
            finally
            {
                ScanLock.Release();
            }
        }

        private static List<WeChatDatabaseInfo> Cache(List<WeChatDatabaseInfo> result)
        {
            _lastResult = result ?? new List<WeChatDatabaseInfo>();
            _lastScanUtc = DateTime.UtcNow;
            return _lastResult;
        }

        /// <summary>失败时不写入 30 秒负缓存，微信登录后马上重试就能拿到密钥。</summary>
        private static List<WeChatDatabaseInfo> NoResult(List<WeChatDatabaseInfo> fallback)
        {
            _lastResult = null;
            _lastScanUtc = DateTime.MinValue;
            return fallback ?? new List<WeChatDatabaseInfo>();
        }

        private static List<string> FindDbStorageRoots(string storageRoot)
        {
            var result = new List<string>();
            var direct = Path.Combine(storageRoot, "db_storage");
            if (Directory.Exists(direct))
                result.Add(direct);

            try
            {
                foreach (var dir in Directory.GetDirectories(storageRoot, "db_storage", SearchOption.AllDirectories))
                    result.Add(dir);
            }
            catch
            {
                // 忽略无权限目录。
            }
            return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static List<WeChatDbFileInfo> BuildDbInventory(List<string> dbRoots, Action<string> log)
        {
            var result = new List<WeChatDbFileInfo>();
            foreach (var dbRoot in dbRoots)
            {
                string[] files;
                try { files = Directory.GetFiles(dbRoot, "*.db", SearchOption.AllDirectories); }
                catch (Exception ex)
                {
                    log?.Invoke($"读取 db_storage 失败：{ex.Message}");
                    continue;
                }

                foreach (var file in files)
                {
                    try
                    {
                        byte[] page1;
                        using (var stream = new FileStream(
                                   file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            page1 = new byte[4096];
                            var total = 0;
                            while (total < page1.Length)
                            {
                                var read = stream.Read(page1, total, page1.Length - total);
                                if (read == 0)
                                    break;
                                total += read;
                            }
                            if (total < page1.Length)
                                continue;
                        }

                        result.Add(new WeChatDbFileInfo
                        {
                            DbStorage = dbRoot,
                            FullPath = file,
                            FileName = Path.GetFileName(file).ToLowerInvariant(),
                            Page1 = page1,
                            SaltHex = Convert.ToHexString(page1, 0, 16).ToLowerInvariant()
                        });
                    }
                    catch
                    {
                        // 单个 DB 读取失败不影响其它库。
                    }
                }
            }

            return result.GroupBy(d => d.FullPath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
        }

        private static Dictionary<string, List<WeChatDbFileInfo>> BuildSaltMap(List<WeChatDbFileInfo> dbFiles)
        {
            var result = new Dictionary<string, List<WeChatDbFileInfo>>(StringComparer.OrdinalIgnoreCase);
            foreach (var db in dbFiles)
            {
                if (!result.TryGetValue(db.SaltHex, out var list))
                    result[db.SaltHex] = list = new List<WeChatDbFileInfo>();
                list.Add(db);
            }
            return result;
        }

        private static int CountCoveredDbs(
            Dictionary<string, Dictionary<string, string>> found,
            List<WeChatDbFileInfo> dbFiles)
            => dbFiles.Count(db => found.TryGetValue(db.DbStorage, out var keys) && keys.ContainsKey(db.FileName));

        private static void MergeKeys(
            Dictionary<string, Dictionary<string, string>> found,
            Dictionary<string, byte[]> keys,
            List<WeChatDbFileInfo> dbFiles)
        {
            foreach (var pair in keys)
            {
                var db = dbFiles.FirstOrDefault(d =>
                    string.Equals(d.FullPath, pair.Key, StringComparison.OrdinalIgnoreCase));
                if (db == null)
                    continue;
                if (!found.TryGetValue(db.DbStorage, out var dbKeys))
                    found[db.DbStorage] = dbKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                dbKeys[db.FileName] = WeChatKeyProbe.ToKeyExpression(pair.Value);
            }
        }

        /// <summary>
        /// 校验缓存条目里是否至少有一个密钥仍能解开当前 DB（避免旧密钥一直缓存导致读取失败）。
        /// 无法定位 DB 时返回 false，让调用方重新走自动提取。
        /// </summary>
        public static bool IsKeyUsable(WeChatDatabaseInfo entry, Action<string> log = null)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.DbStorage) || !Directory.Exists(entry.DbStorage))
                return false;

            string[] files;
            try { files = Directory.GetFiles(entry.DbStorage, "*.db", SearchOption.AllDirectories); }
            catch (Exception ex)
            {
                log?.Invoke($"校验缓存密钥失败：{ex.Message}");
                return false;
            }

            foreach (var file in files)
            {
                try
                {
                    byte[] page1;
                    using (var stream = new FileStream(
                               file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        page1 = new byte[4096];
                        var total = 0;
                        while (total < page1.Length)
                        {
                            var read = stream.Read(page1, total, page1.Length - total);
                            if (read == 0)
                                break;
                            total += read;
                        }
                        if (total < page1.Length)
                            continue;
                    }

                    var fileName = Path.GetFileName(file).ToLowerInvariant();
                    if (entry.DbKeys != null &&
                        entry.DbKeys.TryGetValue(fileName, out var key) &&
                        VerifyKeyExpression(key, page1))
                        return true;
                    if (VerifyKeyExpression(entry.Key, page1))
                        return true;
                }
                catch
                {
                    // 单个 DB 不可读不影响其它库。
                }
            }
            return false;
        }

        private static bool VerifyKeyExpression(string expression, byte[] page1)
        {
            if (string.IsNullOrWhiteSpace(expression))
                return false;
            var raw = expression.Trim();
            if (raw.StartsWith("x'", StringComparison.OrdinalIgnoreCase) && raw.EndsWith("'"))
                raw = raw.Substring(2, raw.Length - 3);

            if (raw.Length > 0 && (raw.Length & 1) == 0 && raw.All(Uri.IsHexDigit))
            {
                try { return WeChatKeyProbe.VerifyKey(Convert.FromHexString(raw), page1, null); }
                catch (FormatException) { return false; }
            }

            try
            {
                var bytes = Convert.FromBase64String(raw);
                return bytes.Length > 0 && WeChatKeyProbe.VerifyKey(bytes, page1, null);
            }
            catch (FormatException)
            {
                return false;
            }
        }

        private static List<int> FindWeChatProcessIds()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Weixin", "WeChatAppEx", "WeChat"
            };
            return Process.GetProcesses()
                .Where(p => names.Contains(p.ProcessName))
                .Select(p => p.Id)
                .Distinct()
                .ToList();
        }

        private static void ScanProcess(
            int pid,
            Dictionary<string, List<WeChatDbFileInfo>> saltMap,
            Dictionary<string, Dictionary<string, string>> found,
            Action<string> log)
        {
            using var process = NativeMethods.OpenProcessHandle(
                PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
            if (process.IsInvalid || process.IsClosed)
            {
                log?.Invoke($"读取微信进程内存失败：PID {pid} 拒绝访问（需要同用户/管理员权限）。");
                return;
            }

            var mbiSize = Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION64));
            ulong address = 0;
            var buffer = new byte[ChunkSize + PatternBytes];

            while (true)
            {
                var result = VirtualQueryEx(process, new IntPtr(unchecked((long)address)), out var mbi, new IntPtr(mbiSize));
                if (result == IntPtr.Zero)
                    break;

                var regionSize = mbi.RegionSize;
                var protect = mbi.Protect & 0xFF;
                if (mbi.State == MEM_COMMIT && regionSize > 0 && regionSize < MaxRegionSize &&
                    (protect & 0xE6) != 0 && (mbi.Protect & PAGE_GUARD) == 0)
                {
                    ScanRegion(process, mbi.BaseAddress, regionSize, saltMap, found, buffer);
                }

                var next = mbi.BaseAddress + regionSize;
                if (next <= address)
                    break;
                address = next;
            }
        }

        private static void ScanRegion(
            SafeProcessHandle process,
            ulong baseAddress,
            ulong regionSize,
            Dictionary<string, List<WeChatDbFileInfo>> saltMap,
            Dictionary<string, Dictionary<string, string>> found,
            byte[] buffer)
        {
            var tailLength = 0;
            ulong offset = 0;

            while (offset < regionSize)
            {
                var want = (int)Math.Min((ulong)ChunkSize, regionSize - offset);
                var ok = ReadProcessMemory(
                    process,
                    new IntPtr(unchecked((long)(baseAddress + offset))),
                    buffer,
                    new UIntPtr((uint)want),
                    out var read);

                if (!ok || read.ToUInt64() == 0)
                    break;

                var readCount = (int)read.ToUInt64();
                var total = tailLength + readCount;
                ScanBuffer(buffer, total, saltMap, found);

                tailLength = Math.Min(PatternBytes - 1, total);
                if (tailLength > 0)
                    Buffer.BlockCopy(buffer, total - tailLength, buffer, 0, tailLength);

                offset += (ulong)readCount;
            }
        }

        private static void ScanBuffer(
            byte[] buffer,
            int length,
            Dictionary<string, List<WeChatDbFileInfo>> saltMap,
            Dictionary<string, Dictionary<string, string>> found)
        {
            var text = Encoding.ASCII.GetString(buffer, 0, length);
            foreach (Match match in KeyPattern.Matches(text))
            {
                var hex = match.Groups[1].Value.ToLowerInvariant();
                var salt = hex.Substring(64, 32);
                if (!saltMap.TryGetValue(salt, out var dbs))
                    continue;

                var keyBytes = Convert.FromHexString(hex.Substring(0, 64));
                var explicitSalt = Convert.FromHexString(salt);
                foreach (var db in dbs)
                {
                    string key = null;
                    if (WeChatKeyProbe.VerifyKey(keyBytes, db.Page1, null))
                        key = "x'" + hex.Substring(0, 64) + "'";
                    else if (WeChatKeyProbe.VerifyKey(keyBytes, db.Page1, explicitSalt))
                        key = "x'" + hex + "'";
                    if (key == null)
                        continue;

                    if (!found.TryGetValue(db.DbStorage, out var dbKeys))
                        found[db.DbStorage] = dbKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    dbKeys[db.FileName] = key;
                }
            }
        }

        private static string InferWxId(string dbStorage)
        {
            var parent = new DirectoryInfo(dbStorage).Parent;
            return parent?.Name ?? "default";
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_BASIC_INFORMATION64
        {
            public ulong BaseAddress;
            public ulong AllocationBase;
            public uint AllocationProtect;
            public uint Alignment1;
            public ulong RegionSize;
            public uint State;
            public uint Protect;
            public uint Type;
            public uint Alignment2;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualQueryEx(
            SafeProcessHandle hProcess,
            IntPtr lpAddress,
            out MEMORY_BASIC_INFORMATION64 lpBuffer,
            IntPtr dwLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadProcessMemory(
            SafeProcessHandle hProcess,
            IntPtr lpBaseAddress,
            byte[] lpBuffer,
            UIntPtr nSize,
            out UIntPtr lpNumberOfBytesRead);

        private static class NativeMethods
        {
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

            public static Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcessHandle(
                uint desiredAccess, bool inheritHandle, int processId)
                => new Microsoft.Win32.SafeHandles.SafeProcessHandle(
                    OpenProcess(desiredAccess, inheritHandle, processId), true);
        }
    }
}
