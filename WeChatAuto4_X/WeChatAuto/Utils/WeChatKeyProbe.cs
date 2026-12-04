using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WeChatAuto.Utils
{
    /// <summary>
    /// 微信 4.x 密钥探针：只读读取 Weixin.exe 进程内存与 weixin.dll 文件。
    /// <para>与 wechatauto-replica/wechatauto/db.py 同源的两条路径：</para>
    /// <list type="number">
    /// <item>扫描 <c>com.Tencent.WCDB.Config.Cipher</c> 配置对象，XOR 还原密文 blob，提取逐库 raw key；</item>
    /// <item>从 <c>weixin.dll</c> 的 <c>global_config</c> 指针链取主密钥，PBKDF2 派生逐库密钥。</item>
    /// </list>
    /// 所有候选都用 SQLCipher 4 页 1 HMAC-SHA512 校验，避免误报。
    /// 不注入、不 hook、不写目标进程。
    /// </summary>
    internal sealed class WeChatKeyProbe : IDisposable
    {
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint PROCESS_QUERY_INFORMATION = 0x0400;
        private const uint MEM_COMMIT = 0x1000;
        private const uint PAGE_GUARD = 0x100;
        private const uint TH32CS_SNAPMODULE = 0x08;
        private const uint TH32CS_SNAPMODULE32 = 0x10;

        private const int PageSize = 4096;
        private const int ReserveSize = 80;
        private const int ChunkSize = 1024 * 1024;
        private const ulong MaxRegionSize = 256UL * 1024 * 1024;
        private const ulong MaxReadSize = 512UL * 1024 * 1024;
        private const ulong MinPointer = 0x10000;
        private const ulong MaxPointer = 0x800000000000;

        private const string ConfigCipherName = "com.Tencent.WCDB.Config.Cipher";
        private static readonly byte[] ConfigCipherNameBytes = Encoding.ASCII.GetBytes(ConfigCipherName);
        private static readonly byte[] ConfigXorMask = Convert.FromHexString(
            "d2c7442458020000004889442450488b" +
            "450048844c2448488944254048584c24");
        private static readonly Regex HexLiteralPattern = new Regex(
            @"[xX]'([0-9a-fA-F]{64,192})'", RegexOptions.Compiled);

        private const string MasterPatternHex =
            "83ec404889d64889cb0f57c00f1142100f11024c8bb1c8020000" +
            "4883b9d0020000107209488b9bb8020000eb074881c3b8020000" +
            "4d85f60f880a0200004983fe10736d4c89761048c746180f0000" +
            "000f10030f110648b8";
        private static readonly byte[] MasterPattern = Convert.FromHexString(MasterPatternHex);
        private static readonly string[] MasterVerifyHex =
        {
            "488944242048b8", "488944242848b8", "488944243048b8"
        };
        private static readonly byte[] ConfigLandmark = Encoding.ASCII.GetBytes("global_config");
        private const int CfgPtrBack = 0x138;
        private const int CfgOffset = 0x68;
        private const int CfgCipherOffset = 0x2B8;

        private readonly IntPtr _handle;
        private readonly Action<string> _log;

        private WeChatKeyProbe(IntPtr handle, int pid, Action<string> log)
        {
            _handle = handle;
            Pid = pid;
            _log = log;
        }

        public int Pid { get; }

        public static WeChatKeyProbe Open(int pid, Action<string> log = null)
        {
            if (IntPtr.Size != 8)
                log?.Invoke("当前 SDK 运行在 32 位进程，无法读取 64 位 Weixin.exe 内存；请改用 64 位运行。");

            var handle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, pid);
            if (handle == IntPtr.Zero)
            {
                log?.Invoke($"读取微信进程内存失败：PID {pid} 拒绝访问（需要同用户/管理员权限，且进程不能是 32 位）。");
                return null;
            }
            return new WeChatKeyProbe(handle, pid, log);
        }

        /// <summary>遍历 Weixin.exe 进程名。</summary>
        public static List<int> FindWeixinProcessIds()
        {
            return Process.GetProcesses()
                .Where(p => string.Equals(p.ProcessName, "Weixin", StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Id)
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// 扫描 Config.Cipher 对象，返回「DB 完整路径 → 32/48 字节 raw key」。
        /// 48 字节表示 key + 显式 salt（SQLCipher 明文头模式）。
        /// </summary>
        public Dictionary<string, byte[]> ScanConfigCipher(IReadOnlyList<WeChatDbFileInfo> dbFiles)
        {
            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (dbFiles == null || dbFiles.Count == 0)
                return result;

            var needles = FindAll(ConfigCipherNameBytes);
            _log?.Invoke($"PID {Pid}：找到 Config.Cipher 名称 {needles.Count} 处");
            if (needles.Count == 0)
                return result;

            var needleSet = new HashSet<ulong>(needles);
            var tested = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var pageCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

            foreach (var needle in needles)
            {
                var pair = new byte[16];
                BinaryPrimitives.WriteUInt64LittleEndian(pair.AsSpan(0, 8), needle);
                BinaryPrimitives.WriteUInt64LittleEndian(
                    pair.AsSpan(8, 8), (ulong)ConfigCipherNameBytes.Length);

                foreach (var qaddr in FindAll(pair))
                {
                    if (qaddr < 0x10)
                        continue;
                    var node = Read(qaddr - 0x10, 0x50);
                    if (node.Length < 0x40)
                        continue;
                    if (!needleSet.Contains(ReadUInt64(node, 0x10)) ||
                        ReadUInt64(node, 0x18) != (ulong)ConfigCipherNameBytes.Length)
                        continue;

                    var configPtr = ReadUInt64(node, 0x28);
                    if (!IsPointer(configPtr))
                        continue;

                    var obj = Read(configPtr + 0x88, 0x28);
                    if (obj.Length < 0x18)
                        continue;
                    var dataPtr = ReadUInt64(obj, 0x8);
                    var dataLen = ReadUInt64(obj, 0x10);
                    if (dataLen <= 0 || dataLen > 1024 || !IsPointer(dataPtr))
                        continue;

                    var blob = Read(dataPtr, (int)dataLen);
                    if (blob.Length != (int)dataLen)
                        continue;

                    var decoded = new byte[blob.Length];
                    for (var i = 0; i < blob.Length; i++)
                        decoded[i] = (byte)(blob[i] ^ ConfigXorMask[i % ConfigXorMask.Length]);

                    foreach (Match match in HexLiteralPattern.Matches(Encoding.ASCII.GetString(decoded)))
                    {
                        var run = match.Groups[1].Value.ToLowerInvariant();
                        foreach (var start in CandidateStarts(run.Length))
                        {
                            if (start + 64 > run.Length)
                                continue;
                            var candidate = Convert.FromHexString(run.Substring(start, 64));
                            if (!IsProbableKey(candidate))
                                continue;
                            var candidateId = Convert.ToHexString(candidate);
                            if (!tested.Add(candidateId))
                                continue;

                            byte[] explicitSalt = null;
                            if (start + 96 <= run.Length)
                                explicitSalt = Convert.FromHexString(run.Substring(start + 64, 32));

                            foreach (var db in dbFiles)
                            {
                                if (result.ContainsKey(db.FullPath))
                                    continue;
                                if (!pageCache.TryGetValue(db.FullPath, out var page1))
                                    pageCache[db.FullPath] = page1 = db.Page1;

                                // 先用文件头 salt 校验：通过时保存裸 32 字节 key（标准 SQLCipher 布局）。
                                // 只有文件头 salt 不成立时，才保留配置里的显式 salt（明文头模式）。
                                if (VerifyKey(candidate, page1, null))
                                    result[db.FullPath] = candidate;
                                else if (explicitSalt != null && VerifyKey(candidate, page1, explicitSalt))
                                    result[db.FullPath] = candidate.Concat(explicitSalt).ToArray();
                            }
                        }
                    }
                }
            }

            _log?.Invoke($"PID {Pid}：Config.Cipher 校验通过 {result.Count} 个 DB 密钥");
            return result;
        }

        /// <summary>
        /// 从 weixin.dll 的 global_config 指针链提取主密钥（32 字节）。
        /// 失败返回 null（不同微信小版本锚点可能漂移，此时由 Config.Cipher 路径兜底）。
        /// </summary>
        public MasterKeyInfo ExtractMasterKey()
        {
            var module = FindWeixinModule();
            if (module == null)
            {
                _log?.Invoke($"PID {Pid}：未找到 weixin.dll 模块，跳过主密钥提取。");
                return null;
            }

            var baseAddress = module.Item1;
            var imageSize = module.Item2;
            var dllPath = module.Item3;
            if (imageSize <= 0 || (ulong)imageSize > MaxReadSize)
            {
                _log?.Invoke($"PID {Pid}：weixin.dll 映像大小异常（{imageSize}），跳过主密钥提取。");
                return null;
            }

            var image = Read(baseAddress, (int)imageSize);
            if (image.Length != imageSize)
            {
                _log?.Invoke($"PID {Pid}：读取 weixin.dll 映像不完整，跳过主密钥提取。");
                return null;
            }

            var pos = -1;
            var nameLen = (uint)ConfigLandmark.Length;
            for (var i = image.Length - 12; i >= 0x10; i -= 8)
            {
                if (BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i, 4)) != nameLen)
                    continue;
                var cap = BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(i + 8, 4));
                if ((cap | 0xF) != 0xF)
                    continue;
                var start = i - 0x10;
                if (image.AsSpan(start, ConfigLandmark.Length).SequenceEqual(ConfigLandmark))
                {
                    pos = i;
                    break;
                }
            }
            if (pos < CfgPtrBack)
            {
                _log?.Invoke($"PID {Pid}：weixin.dll 中未找到 global_config 锚点（版本可能不匹配）。");
                return null;
            }

            var v18 = ReadUInt64(baseAddress + (ulong)(pos - CfgPtrBack));
            if (!IsPointer(v18))
                return null;
            var cfg = ReadUInt64(v18 + CfgOffset);
            if (!IsPointer(cfg))
                return null;

            var cipher = ReadStdStringBytes(cfg + CfgCipherOffset);
            if (cipher == null || cipher.Length == 0)
                return null;
            var material = ExtractXorMaterial(dllPath);
            if (material == null || material.Length != cipher.Length)
            {
                _log?.Invoke($"PID {Pid}：weixin.dll 版本不匹配，无法还原主密钥 XOR 材料。");
                return null;
            }

            var master = new byte[cipher.Length];
            for (var i = 0; i < cipher.Length; i++)
                master[i] = (byte)(cipher[i] ^ material[i]);

            var wxid = ReadStdString(cfg + 0x48);
            _log?.Invoke($"PID {Pid}：主密钥提取成功，长度 {master.Length} 字节" +
                         (string.IsNullOrEmpty(wxid) ? string.Empty : $"，账号 {wxid}"));
            return new MasterKeyInfo(master, wxid);
        }

        /// <summary>用主密钥派生所有 DB 密钥，只保留通过页 1 HMAC 校验的结果。</summary>
        public static Dictionary<string, byte[]> DeriveKeys(
            MasterKeyInfo master,
            IReadOnlyList<WeChatDbFileInfo> dbFiles,
            int kdfIterations)
        {
            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            if (master?.Key == null || master.Key.Length != 32 || dbFiles == null)
                return result;

            var iterations = kdfIterations > 0 ? kdfIterations : 256000;
            foreach (var db in dbFiles)
            {
                if (db.Page1 == null || db.Page1.Length < PageSize)
                    continue;
                var derived = Pbkdf2Sha512(master.Key, db.Page1.AsSpan(0, 16).ToArray(), iterations, 32);
                if (VerifyKey(derived, db.Page1, null))
                    result[db.FullPath] = derived;
            }
            return result;
        }

        /// <summary>SQLCipher 4 页 1 HMAC-SHA512 校验（裸 key 或 key+显式 salt）。</summary>
        public static bool VerifyKey(byte[] encKey, byte[] page1, byte[] explicitSalt)
        {
            if (encKey == null || page1 == null || page1.Length < PageSize)
                return false;

            var key = encKey;
            var salt = explicitSalt;
            if (key.Length == 48 && salt == null)
            {
                salt = encKey.Skip(32).Take(16).ToArray();
                key = encKey.Take(32).ToArray();
            }
            if (salt == null)
                salt = page1.Take(16).ToArray();
            if (key.Length != 32 || salt.Length != 16)
                return false;

            var macSalt = new byte[16];
            for (var i = 0; i < 16; i++)
                macSalt[i] = (byte)(salt[i] ^ 0x3A);
            // SQLCipher 4 的 HMAC key 同样由 2 次 PBKDF2 派生，长度等于主密钥长度（32 字节）。
            var macKey = Pbkdf2Sha512(key, macSalt, 2, 32);

            var pageNo = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(pageNo, 1);
            var stored = new ReadOnlySpan<byte>(page1, PageSize - 64, 64);

            // 标准 SQLCipher 4 的 HMAC 覆盖密文（16..4016）；wechatauto-replica 的
            // WCDB 校验把页尾 IV 也算进去（16..4032）。两种规则都接受，避免版本差异误判。
            foreach (var dataEnd in new[] { PageSize - ReserveSize, PageSize - ReserveSize + 16 })
            {
                using var hmac = new HMACSHA512(macKey);
                hmac.TransformBlock(page1, 16, dataEnd - 16, null, 0);
                hmac.TransformFinalBlock(pageNo, 0, pageNo.Length);
                if (CryptographicOperations.FixedTimeEquals(hmac.Hash, stored))
                    return true;
            }
            return false;
        }

        public static string ToKeyExpression(byte[] key)
            => "x'" + Convert.ToHexString(key ?? Array.Empty<byte>()).ToLowerInvariant() + "'";

        private static IEnumerable<int> CandidateStarts(int length)
        {
            if (length <= 96)
            {
                yield return 0;
                yield break;
            }

            var seen = new HashSet<int>();
            for (var start = 0; start < length; start += 32)
            {
                if (start + 64 > length || !seen.Add(start))
                    continue;
                yield return start;
            }
            if (seen.Add(length - 64))
                yield return length - 64;
        }

        private static bool IsProbableKey(byte[] key)
            => key.Length == 32 && key.Distinct().Count() >= 15;

        private static byte[] Pbkdf2Sha512(byte[] password, byte[] salt, int iterations, int outputLength)
            => Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA512, outputLength);

        private static bool IsPointer(ulong value) => value >= MinPointer && value < MaxPointer;

        private static ulong ReadUInt64(byte[] buffer, int offset)
            => BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(offset, 8));

        private static uint ReadUInt32(byte[] buffer, int offset)
            => BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset, 4));

        private ulong ReadUInt64(ulong address)
        {
            var bytes = Read(address, 8);
            return bytes.Length == 8 ? ReadUInt64(bytes, 0) : 0;
        }

        private string ReadStdString(ulong address)
        {
            var bytes = ReadStdStringBytes(address);
            return bytes == null || bytes.Length == 0 ? string.Empty : Encoding.UTF8.GetString(bytes);
        }

        private byte[] ReadStdStringBytes(ulong address)
        {
            var sizeBytes = Read(address + 16, 8);
            if (sizeBytes.Length < 8)
                return null;
            var size = ReadUInt64(sizeBytes, 0);
            if (size <= 0 || size > 0x400)
                return null;

            var capBytes = Read(address + 24, 4);
            var cap = capBytes.Length >= 4 ? ReadUInt32(capBytes, 0) : 0U;
            byte[] data;
            if ((cap | 0xF) == 0xF)
            {
                data = Read(address, (int)size);
            }
            else
            {
                var ptr = ReadUInt64(address);
                if (!IsPointer(ptr))
                    return null;
                data = Read(ptr, (int)size);
            }
            return data.Length == (int)size ? data : null;
        }

        private static byte[] ExtractXorMaterial(string dllPath)
        {
            byte[] data;
            try
            {
                data = File.ReadAllBytes(dllPath);
            }
            catch
            {
                return null;
            }

            var hit = FindSequence(data, MasterPattern);
            if (hit < 0)
                return null;

            var take = Math.Min(200, data.Length - hit - MasterPattern.Length);
            if (take <= 0)
                return null;
            var hex = Convert.ToHexString(data, hit + MasterPattern.Length, take).ToLowerInvariant();
            var material = new StringBuilder();
            foreach (var verify in MasterVerifyHex)
            {
                if (hex.Length < 30 || hex.Substring(16, 14) != verify)
                    return null;
                material.Append(hex, 0, 16);
                hex = hex.Substring(30);
            }
            if (hex.Length < 16)
                return null;
            material.Append(hex, 0, 16);

            try
            {
                var result = Convert.FromHexString(material.ToString());
                return result.Length == 32 ? result : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        private static int FindSequence(byte[] haystack, byte[] needle)
            => haystack.AsSpan().IndexOf(needle);

        private Tuple<ulong, int, string> FindWeixinModule()
        {
            var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)Pid);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                return null;

            try
            {
                var entry = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W)) };
                if (!Module32FirstW(snapshot, ref entry))
                    return null;
                do
                {
                    if (string.Equals(entry.szModule, "weixin.dll", StringComparison.OrdinalIgnoreCase))
                        return Tuple.Create((ulong)entry.modBaseAddr.ToInt64(), (int)entry.modBaseSize, entry.szExePath);
                    entry.dwSize = (uint)Marshal.SizeOf(typeof(MODULEENTRY32W));
                } while (Module32NextW(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return null;
        }

        private List<ulong> FindAll(byte[] needle)
        {
            var result = new List<ulong>();
            if (needle.Length == 0 || needle.Length > 256)
                return result;

            var overlap = needle.Length - 1;
            var buffer = new byte[ChunkSize + overlap];
            var chunk = new byte[ChunkSize];
            ulong address = 0;

            while (true)
            {
                if (VirtualQueryEx(_handle, new IntPtr(unchecked((long)address)), out var mbi, new IntPtr(Marshal.SizeOf(typeof(MEMORY_BASIC_INFORMATION64)))) == IntPtr.Zero)
                    break;

                if (IsReadableRegion(mbi))
                {
                    var baseAddress = mbi.BaseAddress;
                    var regionSize = mbi.RegionSize;
                    ulong offset = 0;
                    var tail = 0;

                    while (offset < regionSize)
                    {
                        var want = (int)Math.Min((ulong)ChunkSize, regionSize - offset);
                        var read = ReadInto(baseAddress + offset, chunk, want);
                        if (read <= 0)
                            break;
                        Buffer.BlockCopy(chunk, 0, buffer, tail, read);
                        var total = tail + read;

                        var searchFrom = 0;
                        while (searchFrom <= total - needle.Length)
                        {
                            var index = buffer.AsSpan(searchFrom, total - searchFrom).IndexOf(needle);
                            if (index < 0)
                                break;
                            var hit = searchFrom + index;
                            result.Add(baseAddress + offset - (ulong)tail + (ulong)hit);
                            searchFrom = hit + 1;
                        }

                        tail = Math.Min(overlap, total);
                        if (tail > 0)
                            Buffer.BlockCopy(buffer, total - tail, buffer, 0, tail);
                        offset += (ulong)read;
                    }
                }

                var next = mbi.BaseAddress + mbi.RegionSize;
                if (next <= address)
                    break;
                address = next;
            }
            return result;
        }

        private byte[] Read(ulong address, int length)
        {
            if (length <= 0 || (ulong)length > MaxReadSize)
                return Array.Empty<byte>();
            var result = new byte[length];
            var read = ReadInto(address, result, length);
            return read == length ? result : result.Take(read).ToArray();
        }

        private int ReadInto(ulong address, byte[] buffer, int length)
        {
            if (ReadProcessMemory(_handle, new IntPtr(unchecked((long)address)), buffer,
                    new UIntPtr((uint)length), out var read) && read.ToUInt64() > 0)
                return (int)Math.Min(read.ToUInt64(), (ulong)length);
            return 0;
        }

        private static bool IsReadableRegion(MEMORY_BASIC_INFORMATION64 mbi)
        {
            var protect = mbi.Protect & 0xFF;
            return mbi.State == MEM_COMMIT && mbi.RegionSize > 0 &&
                   mbi.RegionSize < MaxRegionSize && (protect & 0xE6) != 0 &&
                   (mbi.Protect & PAGE_GUARD) == 0;
        }

        public void Dispose()
        {
            if (_handle != IntPtr.Zero)
                CloseHandle(_handle);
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

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MODULEENTRY32W
        {
            public uint dwSize;
            public uint th32ModuleID;
            public uint th32ProcessID;
            public uint GlblcntUsage;
            public uint ProccntUsage;
            public IntPtr modBaseAddr;
            public uint modBaseSize;
            public IntPtr hModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
            public string szModule;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExePath;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualQueryEx(
            IntPtr process, IntPtr address, out MEMORY_BASIC_INFORMATION64 buffer, IntPtr length);

        [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "ReadProcessMemory")]
        private static extern bool ReadProcessMemory(
            IntPtr process, IntPtr address, [Out] byte[] buffer, UIntPtr size, out UIntPtr read);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Module32FirstW(IntPtr snapshot, ref MODULEENTRY32W entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool Module32NextW(IntPtr snapshot, ref MODULEENTRY32W entry);
    }

    /// <summary>从 weixin.dll cfg 还原出的主密钥。</summary>
    internal sealed class MasterKeyInfo
    {
        public MasterKeyInfo(byte[] key, string wxid)
        {
            Key = key;
            WxId = wxid;
        }

        public byte[] Key { get; }
        public string WxId { get; }
    }

    /// <summary>一个待匹配密钥的微信 DB 文件（含页 1，用于 HMAC 校验）。</summary>
    internal sealed class WeChatDbFileInfo
    {
        public string DbStorage { get; set; }
        public string FullPath { get; set; }
        public string FileName { get; set; }
        public byte[] Page1 { get; set; }
        public string SaltHex { get; set; }
    }
}
